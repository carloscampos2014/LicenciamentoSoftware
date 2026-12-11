-- =========================================================
-- V012 - Módulo financeiro de licenças (Fase 0, tarefas 0.6/0.7)
-- Spec: docs/spec-fase-0-decisoes-fundacao.md (seções 7 e 8)
--
-- Cria as cinco tabelas do módulo financeiro e a flag por vendedor
-- (cliente.modulo_financeiro_ativo, desligada por padrão para todos,
-- inclusive vendedores existentes).
--
-- Garantias desta migration:
--   * Nenhuma licença existente é alterada (vigência, quantidade ou
--     status) e nenhuma licença ganha contrato retroativamente.
--   * Valores monetários em centavos (inteiro); datas de vigência e
--     vencimento em DATE (sem hora); prazos da régua como dados em
--     configuracao_regua, nunca constantes no código.
--   * Baixa e evento de trilha são imutáveis (trigger bloqueia
--     UPDATE/DELETE): correção de baixa é um novo lançamento de
--     estorno (tipo = 'estorno', valor negativo).
--   * Baixa maior que o saldo do título é rejeitada no banco
--     (trigger): não existe registro de excedente nesta fase; a
--     reconciliação de pagamentos divergentes é da Fase 4.
--   * Baixa parcial é permitida; o título só vira 'baixado' quando
--     a soma das baixas cobre o valor (trigger mantém o status).
--
-- Idempotente no padrão do projeto (IF NOT EXISTS / WHERE NOT EXISTS),
-- embora o DbUp já ignore scripts aplicados (schemaversions).
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TABLE IF EXISTS evento_trilha, baixa, titulo,
--                        configuracao_regua, contrato;
--   DROP FUNCTION IF EXISTS fn_baixa_validar_saldo();
--   DROP FUNCTION IF EXISTS fn_baixa_atualizar_status_titulo();
--   DROP FUNCTION IF EXISTS fn_financeiro_imutavel();
--   ALTER TABLE cliente DROP COLUMN IF EXISTS modulo_financeiro_ativo;
-- O rollback não toca em nenhuma tabela existente de licenças.
-- =========================================================

-- ---------------------------------------------------------
-- Flag do módulo financeiro por vendedor (cliente = tenant/vendedor)
-- Desligada por padrão: com a flag desligada, nenhuma tela ou
-- validação muda. Ligar/desligar nunca cria nem apaga dados
-- financeiros já registrados.
-- ---------------------------------------------------------
ALTER TABLE cliente
    ADD COLUMN IF NOT EXISTS modulo_financeiro_ativo BOOLEAN NOT NULL DEFAULT FALSE;

COMMENT ON COLUMN cliente.modulo_financeiro_ativo IS
    'Flag do módulo financeiro de licenças por vendedor (Fase 0, tarefa 0.7). Desligada por padrão; com ela desligada a validação de licença é idêntica à anterior ao módulo.';

-- ---------------------------------------------------------
-- contrato — acordo de venda de licença pelo vendedor
-- Um contrato pertence a um vendedor (cliente) e gera uma licença
-- (licenca_id). licenca_id é anulável para permitir cadastrar o
-- contrato antes da emissão da licença; contratos nascem de vendas
-- novas ou de cadastro explícito do vendedor, nunca retroativos.
-- cliente_* é o cliente final do vendedor (nome/documento/contato):
-- não é usuário da plataforma (fronteira da seção 9 da spec).
-- ---------------------------------------------------------
CREATE TABLE IF NOT EXISTS contrato (
    id                      UUID         PRIMARY KEY DEFAULT uuid_generate_v4(),
    id_cliente              UUID         NOT NULL REFERENCES cliente(id),
    cliente_nome            VARCHAR(200) NOT NULL,
    cliente_documento       VARCHAR(20),
    cliente_contato         VARCHAR(300),
    licenca_id              UUID         REFERENCES licenca(id),
    tipo                    VARCHAR(20)  NOT NULL
        CHECK (tipo IN ('assinatura', 'compra_unica')),
    periodicidade           VARCHAR(20)
        CHECK (periodicidade IN ('mensal', 'trimestral', 'quadrimestral', 'semestral', 'anual')),
    valor_periodo_centavos  BIGINT       NOT NULL CHECK (valor_periodo_centavos >= 0),
    quantidade_contratada   INTEGER      NOT NULL CHECK (quantidade_contratada > 0),
    dia_vencimento          INTEGER      CHECK (dia_vencimento BETWEEN 1 AND 31),
    periodo_teste_dias      INTEGER      NOT NULL DEFAULT 7 CHECK (periodo_teste_dias >= 0),
    status                  VARCHAR(20)  NOT NULL DEFAULT 'ativo'
        CHECK (status IN ('ativo', 'suspenso', 'cancelado', 'encerrado')),
    referencia_fiscal       VARCHAR(300),
    criado_em               TIMESTAMPTZ  NOT NULL DEFAULT now(),
    -- Assinatura tem periodicidade; compra única não tem.
    CHECK ((tipo = 'assinatura' AND periodicidade IS NOT NULL)
        OR (tipo = 'compra_unica' AND periodicidade IS NULL))
);

COMMENT ON TABLE contrato IS
    'Contrato de venda de licença (módulo financeiro, Fase 0). valor_periodo_centavos: na assinatura é o valor do período; na compra única, o valor total. referencia_fiscal é apenas registro (o módulo não emite nota). periodo_teste_dias: definido pelo vendedor no contrato; 7 é a sugestão pré-selecionada da decisão 0.4.';

CREATE INDEX IF NOT EXISTS idx_contrato_id_cliente ON contrato(id_cliente);
CREATE INDEX IF NOT EXISTS idx_contrato_licenca    ON contrato(licenca_id);
CREATE INDEX IF NOT EXISTS idx_contrato_status     ON contrato(id_cliente, status);

-- ---------------------------------------------------------
-- titulo — cada cobrança gerada pelo contrato (contas a receber)
-- ---------------------------------------------------------
CREATE TABLE IF NOT EXISTS titulo (
    id                      UUID         PRIMARY KEY DEFAULT uuid_generate_v4(),
    contrato_id             UUID         NOT NULL REFERENCES contrato(id),
    numero                  INTEGER      NOT NULL CHECK (numero > 0),
    tipo                    VARCHAR(30)  NOT NULL
        CHECK (tipo IN ('periodo', 'pro_rata', 'parcela_compra_unica')),
    valor_centavos          BIGINT       NOT NULL CHECK (valor_centavos > 0),
    vencimento              DATE         NOT NULL,
    status                  VARCHAR(20)  NOT NULL DEFAULT 'aberto'
        CHECK (status IN ('aberto', 'baixado', 'vencido', 'cancelado')),
    provedor                VARCHAR(50),
    id_externo_provedor     VARCHAR(200),
    pix_codigo              TEXT,
    criado_em               TIMESTAMPTZ  NOT NULL DEFAULT now(),
    UNIQUE (contrato_id, tipo, numero)
);

COMMENT ON TABLE titulo IS
    'Título a receber do contrato (módulo financeiro, Fase 0). pix_codigo guarda o Pix copia e cola; o QR é gerado a partir dele. provedor/id_externo_provedor identificam a cobrança no provedor Pix (Fase 4).';

CREATE INDEX IF NOT EXISTS idx_titulo_contrato   ON titulo(contrato_id);
CREATE INDEX IF NOT EXISTS idx_titulo_vencimento ON titulo(vencimento);
CREATE INDEX IF NOT EXISTS idx_titulo_status_vencimento ON titulo(status, vencimento);
CREATE UNIQUE INDEX IF NOT EXISTS uq_titulo_provedor_externo
    ON titulo(provedor, id_externo_provedor)
    WHERE provedor IS NOT NULL AND id_externo_provedor IS NOT NULL;

-- ---------------------------------------------------------
-- baixa — pagamento (total ou parcial) de um título
-- Imutável: correção é um novo lançamento de estorno com valor
-- negativo, apontando para a baixa original em estorno_de_id.
-- ---------------------------------------------------------
CREATE TABLE IF NOT EXISTS baixa (
    id                      UUID         PRIMARY KEY DEFAULT uuid_generate_v4(),
    titulo_id               UUID         NOT NULL REFERENCES titulo(id),
    tipo                    VARCHAR(20)  NOT NULL DEFAULT 'baixa'
        CHECK (tipo IN ('baixa', 'estorno')),
    valor_centavos          BIGINT       NOT NULL CHECK (valor_centavos <> 0),
    data_baixa              DATE         NOT NULL DEFAULT CURRENT_DATE,
    origem                  VARCHAR(20)  NOT NULL
        CHECK (origem IN ('webhook', 'manual', 'teste')),
    id_transacao_provedor   VARCHAR(200),
    observacao              TEXT,
    registrado_por          UUID         REFERENCES usuario(id),
    estorno_de_id           UUID         REFERENCES baixa(id),
    criado_em               TIMESTAMPTZ  NOT NULL DEFAULT now(),
    CHECK ((tipo = 'baixa'   AND valor_centavos > 0 AND estorno_de_id IS NULL)
        OR (tipo = 'estorno' AND valor_centavos < 0 AND estorno_de_id IS NOT NULL))
);

COMMENT ON TABLE baixa IS
    'Baixa de título (módulo financeiro, Fase 0). Imutável: UPDATE/DELETE bloqueados por trigger; correção via lançamento de estorno (valor negativo). Baixa parcial permitida; soma maior que o valor do título é rejeitada por trigger.';

CREATE INDEX IF NOT EXISTS idx_baixa_titulo ON baixa(titulo_id);
-- Idempotência de webhook: a mesma transação do provedor não baixa duas vezes.
CREATE UNIQUE INDEX IF NOT EXISTS uq_baixa_transacao_provedor
    ON baixa(titulo_id, id_transacao_provedor)
    WHERE id_transacao_provedor IS NOT NULL;

-- ---------------------------------------------------------
-- evento_trilha — auditoria de tudo que a régua e as baixas fizeram
-- Todo efeito financeiro ou de status gera um evento na mesma
-- transação do efeito (responsabilidade de quem escreve, Fase 1+).
-- ---------------------------------------------------------
CREATE TABLE IF NOT EXISTS evento_trilha (
    id            UUID         PRIMARY KEY DEFAULT uuid_generate_v4(),
    contrato_id   UUID         REFERENCES contrato(id),
    titulo_id     UUID         REFERENCES titulo(id),
    tipo_evento   VARCHAR(40)  NOT NULL
        CHECK (tipo_evento IN ('criacao', 'cobranca_emitida', 'baixa',
                               'mudanca_status_licenca', 'ampliacao',
                               'transferencia', 'cancelamento')),
    descricao     TEXT,
    ator          VARCHAR(20)  NOT NULL
        CHECK (ator IN ('sistema', 'vendedor', 'webhook')),
    dados_antes   JSONB,
    dados_depois  JSONB,
    criado_em     TIMESTAMPTZ  NOT NULL DEFAULT now(),
    CHECK (contrato_id IS NOT NULL OR titulo_id IS NOT NULL)
);

COMMENT ON TABLE evento_trilha IS
    'Trilha de auditoria do módulo financeiro (Fase 0). Imutável: UPDATE/DELETE bloqueados por trigger. Nenhum valor de credencial pode ser gravado em descricao/dados_antes/dados_depois.';

CREATE INDEX IF NOT EXISTS idx_evento_trilha_contrato ON evento_trilha(contrato_id, criado_em);
CREATE INDEX IF NOT EXISTS idx_evento_trilha_titulo   ON evento_trilha(titulo_id, criado_em);

-- ---------------------------------------------------------
-- configuracao_regua — prazos da régua de inadimplência como dados
-- Escopos, do mais específico ao mais geral:
--   contrato_id preenchido        -> régua daquele contrato
--   id_cliente + periodicidade    -> padrão do vendedor
--   periodicidade (sem cliente)   -> padrão global (seed abaixo)
-- Alterar a régua cria nova versão (nova linha com vigência), nunca
-- sobrescreve a anterior: o histórico do que valia fica preservado.
-- Semântica dos prazos (dias de atraso a partir do vencimento):
--   atraso <= dias_carencia       -> carência (licença ativa)
--   atraso <= dias_ate_restrito   -> período restrito
--   atraso >= dias_ate_suspensao  -> licença suspensa
--   prazo_x_dias                  -> prazo X por usuário (decisão 0.1)
-- ---------------------------------------------------------
CREATE TABLE IF NOT EXISTS configuracao_regua (
    id                  UUID         PRIMARY KEY DEFAULT uuid_generate_v4(),
    contrato_id         UUID         REFERENCES contrato(id),
    id_cliente          UUID         REFERENCES cliente(id),
    periodicidade       VARCHAR(20)
        CHECK (periodicidade IN ('mensal', 'trimestral', 'quadrimestral', 'semestral', 'anual')),
    dias_carencia       INTEGER      NOT NULL CHECK (dias_carencia >= 0),
    dias_ate_restrito   INTEGER      NOT NULL CHECK (dias_ate_restrito >= 0),
    dias_ate_suspensao  INTEGER      NOT NULL CHECK (dias_ate_suspensao > 0),
    prazo_x_dias        INTEGER      NOT NULL CHECK (prazo_x_dias >= 0),
    vigencia_inicio     DATE         NOT NULL DEFAULT CURRENT_DATE,
    vigencia_fim        DATE         CHECK (vigencia_fim IS NULL OR vigencia_fim >= vigencia_inicio),
    criado_em           TIMESTAMPTZ  NOT NULL DEFAULT now(),
    CHECK (dias_carencia < dias_ate_restrito
       AND dias_ate_restrito < dias_ate_suspensao),
    -- Padrão de vendedor/global precisa dizer a qual periodicidade se aplica.
    CHECK (contrato_id IS NOT NULL OR periodicidade IS NOT NULL)
);

COMMENT ON TABLE configuracao_regua IS
    'Configuração versionada da régua de inadimplência (módulo financeiro, Fase 0). Prazos são dados, nunca constantes no código. Resolução: contrato > padrão do vendedor > padrão global, sempre a versão vigente na data.';

CREATE INDEX IF NOT EXISTS idx_configuracao_regua_contrato ON configuracao_regua(contrato_id);
CREATE INDEX IF NOT EXISTS idx_configuracao_regua_cliente  ON configuracao_regua(id_cliente, periodicidade);

-- Seed dos padrões globais: tabela de sugestões proporcionais da
-- decisão 0.1 (aprovada em 10/12/2026), como dados — o vendedor pode
-- sobrescrever no padrão dele ou por contrato, sem nova versão do sistema.
INSERT INTO configuracao_regua
    (contrato_id, id_cliente, periodicidade, dias_carencia, dias_ate_restrito, dias_ate_suspensao, prazo_x_dias)
SELECT NULL, NULL, v.periodicidade, v.carencia, v.restrito, v.suspensao, v.prazo_x
FROM (VALUES
    ('mensal',        5, 14, 15, 15),
    ('trimestral',    7, 24, 25, 25),
    ('quadrimestral', 10, 34, 35, 35),
    ('semestral',     10, 44, 45, 45),
    ('anual',         15, 59, 60, 60)
) AS v(periodicidade, carencia, restrito, suspensao, prazo_x)
WHERE NOT EXISTS (
    SELECT 1 FROM configuracao_regua cr
    WHERE cr.contrato_id IS NULL
      AND cr.id_cliente IS NULL
      AND cr.periodicidade = v.periodicidade
);

-- ---------------------------------------------------------
-- Imutabilidade de baixa e evento_trilha
-- ---------------------------------------------------------
CREATE OR REPLACE FUNCTION fn_financeiro_imutavel() RETURNS trigger AS $$
BEGIN
    RAISE EXCEPTION 'Tabela % é imutável: correção é um novo lançamento (estorno/evento), nunca edição ou exclusão.', TG_TABLE_NAME;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_baixa_imutavel ON baixa;
CREATE TRIGGER trg_baixa_imutavel
    BEFORE UPDATE OR DELETE ON baixa
    FOR EACH ROW EXECUTE FUNCTION fn_financeiro_imutavel();

DROP TRIGGER IF EXISTS trg_evento_trilha_imutavel ON evento_trilha;
CREATE TRIGGER trg_evento_trilha_imutavel
    BEFORE UPDATE OR DELETE ON evento_trilha
    FOR EACH ROW EXECUTE FUNCTION fn_financeiro_imutavel();

-- ---------------------------------------------------------
-- Saldo do título: baixa não pode passar do valor do título e
-- estorno não pode passar do total já baixado. A linha do título é
-- travada (FOR UPDATE) para serializar baixas concorrentes do
-- mesmo título (ex.: webhook e baixa manual ao mesmo tempo).
-- ---------------------------------------------------------
CREATE OR REPLACE FUNCTION fn_baixa_validar_saldo() RETURNS trigger AS $$
DECLARE
    v_valor_titulo BIGINT;
    v_status_titulo VARCHAR(20);
    v_total_baixado BIGINT;
BEGIN
    SELECT valor_centavos, status INTO v_valor_titulo, v_status_titulo
    FROM titulo
    WHERE id = NEW.titulo_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Título % não encontrado para a baixa.', NEW.titulo_id;
    END IF;

    IF v_status_titulo = 'cancelado' THEN
        RAISE EXCEPTION 'Título % está cancelado e não aceita baixa.', NEW.titulo_id;
    END IF;

    SELECT COALESCE(SUM(valor_centavos), 0) INTO v_total_baixado
    FROM baixa
    WHERE titulo_id = NEW.titulo_id;

    IF v_total_baixado + NEW.valor_centavos > v_valor_titulo THEN
        RAISE EXCEPTION 'Baixa de % centavos excede o saldo do título % (valor %, já baixado %).',
            NEW.valor_centavos, NEW.titulo_id, v_valor_titulo, v_total_baixado;
    END IF;

    IF v_total_baixado + NEW.valor_centavos < 0 THEN
        RAISE EXCEPTION 'Estorno de % centavos excede o total baixado do título % (já baixado %).',
            NEW.valor_centavos, NEW.titulo_id, v_total_baixado;
    END IF;

    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_baixa_validar_saldo ON baixa;
CREATE TRIGGER trg_baixa_validar_saldo
    BEFORE INSERT ON baixa
    FOR EACH ROW EXECUTE FUNCTION fn_baixa_validar_saldo();

-- ---------------------------------------------------------
-- Status do título acompanha as baixas: fecha ('baixado') quando a
-- soma cobre o valor; um estorno que reabre saldo volta para
-- 'aberto' (a régua recalcula 'vencido' a partir do vencimento).
-- ---------------------------------------------------------
CREATE OR REPLACE FUNCTION fn_baixa_atualizar_status_titulo() RETURNS trigger AS $$
DECLARE
    v_valor_titulo BIGINT;
    v_total_baixado BIGINT;
BEGIN
    SELECT valor_centavos INTO v_valor_titulo
    FROM titulo WHERE id = NEW.titulo_id;

    SELECT COALESCE(SUM(valor_centavos), 0) INTO v_total_baixado
    FROM baixa WHERE titulo_id = NEW.titulo_id;

    IF v_total_baixado >= v_valor_titulo THEN
        UPDATE titulo SET status = 'baixado'
        WHERE id = NEW.titulo_id AND status IN ('aberto', 'vencido');
    ELSE
        UPDATE titulo SET status = 'aberto'
        WHERE id = NEW.titulo_id AND status = 'baixado';
    END IF;

    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_baixa_atualizar_status_titulo ON baixa;
CREATE TRIGGER trg_baixa_atualizar_status_titulo
    AFTER INSERT ON baixa
    FOR EACH ROW EXECUTE FUNCTION fn_baixa_atualizar_status_titulo();
