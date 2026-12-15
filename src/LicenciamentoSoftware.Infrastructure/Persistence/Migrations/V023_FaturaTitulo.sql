-- =========================================================
-- V023 - Módulo financeiro, Fase 3 (tarefa 3.4)
-- Spec: docs/spec-fase-3-cobranca-faturas.md (decisões
-- F4/F5 fechadas em 14/12/2026, issue #293)
--
-- Fatura gerada a partir do título: cada título novo
-- (automático ou manual) nasce com a fatura dele, na
-- mesma transação, e título anterior à Fase 3 ganha a
-- fatura sob demanda pela tela, uma a uma — sem geração
-- retroativa em massa no deploy (F5).
--
-- A fatura é a fotografia da emissão: emissor,
-- cliente final, item (licença/aplicativo, quantidade
-- x preço unitário x meses, desconto), período,
-- vencimento, valor e a regra declarada de multa/juros
-- do contrato (F4 — o cálculo do total com encargos é
-- na hora do pagamento, pelo banco/provedor). Mudar
-- preço, quantidade, desconto, documento ou encargos
-- depois não altera fatura já emitida; título novo,
-- fatura nova. Status não é gravado: a_vencer, vencida,
-- paga, renegociada e cancelada são derivados na
-- leitura do título/contrato (spec 4.2), sem segunda
-- verdade para dessincronizar.
--
-- Numeração F5: mês/ano/documento do vendedor/
-- sequência, ex. 02/2027/12345678000190/00042. O
-- mês/ano é o da competência do título (início do
-- período; sem período, o vencimento) — é o que faz a
-- fatura de fevereiro nascer 02/2027 mesmo quando o
-- job gera o título em 31/01, na antecedência. A
-- sequência é contínua por vendedor (não reinicia no
-- mês nem no ano), atribuída na transação de emissão
-- sob trava consultiva por vendedor, com unicidade
-- (vendedor, sequência) e (vendedor, número) no banco:
-- concorrência e rollback não duplicam número.
-- Renegociação gera fatura substituta com número novo
-- ligada à original por fatura_origem_id; a original
-- fica imutável e só muda o status exibido
-- (renegociada — substituída pela ...).
--
-- Sem link público (F4) e sem PDF aqui: o PDF gerado
-- na hora, anexado ao aviso e baixável pelo vendedor,
-- é a tarefa 3.5; referência fiscal é a 3.6 e os
-- campos do Pix são da Fase 4 — nenhum deles entra
-- nesta migração.
--
-- Aditiva e idempotente no padrão do projeto, embora o
-- DbUp já ignore scripts aplicados. Nenhum contrato,
-- título, baixa ou licença existente muda.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TABLE IF EXISTS fatura;
--   -- Restaurar o CHECK sem os tipos novos (lista da
--   -- V022) só é possível se ainda não houver evento
--   -- fatura_emitida/fatura_substituta gravado; com
--   -- faturas já emitidas, os tipos precisam continuar
--   -- aceitos — a trilha é imutável e o histórico não
--   -- se apaga para desfazer a migração. O rollback
--   -- apaga as faturas emitidas e a sequência: número
--   -- já entregue ao cliente final não pode ser
--   -- reutilizado depois.
-- =========================================================

CREATE TABLE IF NOT EXISTS fatura (
    id                          UUID PRIMARY KEY
        DEFAULT uuid_generate_v4(),
    id_cliente                  UUID NOT NULL
        REFERENCES cliente(id),
    contrato_id                 UUID NOT NULL
        REFERENCES contrato(id),
    titulo_id                   UUID NOT NULL
        REFERENCES titulo(id),
    cliente_final_id            UUID
        REFERENCES cliente_final(id),
    -- Substituta aponta a fatura original (F5); a
    -- original nunca é editada por cima.
    fatura_origem_id            UUID REFERENCES fatura(id),
    sequencia                   BIGINT NOT NULL
        CHECK (sequencia > 0),
    numero                      VARCHAR(60) NOT NULL,
    competencia_mes             INTEGER NOT NULL
        CHECK (competencia_mes BETWEEN 1 AND 12),
    competencia_ano             INTEGER NOT NULL
        CHECK (competencia_ano BETWEEN 2000 AND 9999),
    -- Fotografia do emissor (vendedor) na emissão: se o
    -- documento mudar depois, o número fotografado não
    -- muda; só fatura nova usa o documento novo (A7).
    -- Documento pode ser CNPJ ou CPF (pessoa física).
    emissor_nome                VARCHAR(200) NOT NULL,
    emissor_documento           VARCHAR(20) NOT NULL,
    emissor_tipo_inscricao      INTEGER,
    emissor_email               VARCHAR(300),
    -- Fotografia do cliente final na emissão.
    cliente_final_nome          VARCHAR(200) NOT NULL,
    cliente_final_documento     VARCHAR(20),
    cliente_final_email         VARCHAR(300),
    -- Item fotografado: licença/aplicativo do contrato
    -- e os componentes da conta do título (D4).
    item_descricao              VARCHAR(300) NOT NULL,
    titulo_numero               INTEGER NOT NULL
        CHECK (titulo_numero > 0),
    titulo_tipo                 VARCHAR(30) NOT NULL,
    quantidade                  INTEGER
        CHECK (quantidade IS NULL OR quantidade > 0),
    preco_unitario_centavos     BIGINT
        CHECK (preco_unitario_centavos IS NULL
               OR preco_unitario_centavos >= 0),
    meses                       INTEGER
        CHECK (meses IS NULL OR meses > 0),
    desconto_percentual         NUMERIC(5,2)
        CHECK (desconto_percentual IS NULL
               OR (desconto_percentual >= 0
                   AND desconto_percentual <= 100)),
    valor_centavos              BIGINT NOT NULL
        CHECK (valor_centavos > 0),
    periodo_inicio              DATE,
    periodo_fim                 DATE,
    vencimento                  DATE NOT NULL,
    -- Regra de encargos declarada na emissão (F4): a
    -- fatura declara multa/juros; o total com encargos
    -- é calculado na hora do pagamento.
    multa_percentual            NUMERIC(5,2) NOT NULL
        DEFAULT 0 CHECK (multa_percentual >= 0),
    juros_mensal_percentual     NUMERIC(5,2) NOT NULL
        DEFAULT 0 CHECK (juros_mensal_percentual >= 0),
    emitido_em                  TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    -- Uma fatura vigente por título: emitir de novo é
    -- no-op idempotente, nunca duplicata (spec 4.3).
    CONSTRAINT uq_fatura_titulo UNIQUE (titulo_id),
    -- Sequência contínua e número únicos por vendedor
    -- (F5): a trava de emissão serializa, a unicidade
    -- é a garantia no banco.
    CONSTRAINT uq_fatura_vendedor_sequencia
        UNIQUE (id_cliente, sequencia),
    CONSTRAINT uq_fatura_vendedor_numero
        UNIQUE (id_cliente, numero),
    CHECK (fatura_origem_id IS NULL
           OR fatura_origem_id <> id),
    CHECK (periodo_inicio IS NULL OR periodo_fim IS NULL
           OR periodo_fim >= periodo_inicio)
);

COMMENT ON TABLE fatura IS
    'Fatura de cobrança gerada a partir do título (Fase 3, tarefa 3.4): fotografia imutável da emissão, numeração mês/ano/documento do vendedor/sequência contínua por vendedor (F5), substituta ligada por fatura_origem_id e status derivado na leitura. Não é nota fiscal; PDF é a tarefa 3.5 e Pix é a Fase 4.';

CREATE INDEX IF NOT EXISTS idx_fatura_vendedor
    ON fatura(id_cliente, sequencia);
CREATE INDEX IF NOT EXISTS idx_fatura_contrato
    ON fatura(contrato_id, sequencia);
CREATE INDEX IF NOT EXISTS idx_fatura_origem
    ON fatura(fatura_origem_id)
    WHERE fatura_origem_id IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_fatura_vencimento
    ON fatura(id_cliente, vencimento);

-- Imutabilidade no mesmo padrão de baixa/evento_trilha
-- (função da V012): correção é fatura substituta nova,
-- nunca edição da original.
DROP TRIGGER IF EXISTS trg_fatura_imutavel ON fatura;
CREATE TRIGGER trg_fatura_imutavel
    BEFORE UPDATE OR DELETE ON fatura
    FOR EACH ROW EXECUTE FUNCTION fn_financeiro_imutavel();

-- Trilha da emissão/substituta (spec 4.5), preservando
-- todos os tipos que a V022 já aceitava.
ALTER TABLE evento_trilha
    DROP CONSTRAINT IF EXISTS evento_trilha_tipo_evento_check;

ALTER TABLE evento_trilha
    ADD CONSTRAINT evento_trilha_tipo_evento_check
    CHECK (tipo_evento IN ('criacao', 'edicao', 'encerramento',
                           'vinculo_licenca', 'cobranca_emitida',
                           'titulo_gerado', 'baixa', 'quitacao', 'estorno',
                           'mudanca_status_licenca', 'vigencia',
                           'ampliacao', 'reducao', 'transferencia',
                           'cancelamento', 'regra_alterada',
                           'estagio_confirmado', 'confirmacao_revertida',
                           'renegociacao', 'cancelamento_inadimplencia',
                           'estagio_revertido_baixa',
                           'transicao_estagio',
                           'aviso_cobranca',
                           'cliente_final_avisos',
                           'fatura_emitida',
                           'fatura_substituta'));
