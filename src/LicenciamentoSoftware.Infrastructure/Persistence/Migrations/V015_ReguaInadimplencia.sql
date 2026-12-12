-- =========================================================
-- V015 - Módulo financeiro, Fase 2 (tarefa 2.1)
-- Spec: docs/spec-fase-2-regua-inadimplencia.md (seção 4.4,
-- decisões E2, E3, E5 e E7 fechadas em 12/12/2026)
--
-- Migração ADITIVA de esquema da régua de inadimplência.
-- A tarefa 2.1 entrega o cálculo do estágio (função pura de
-- domínio, calculado na leitura — decisão E1); as colunas e a
-- tabela abaixo são a fundação de esquema da fase inteira,
-- como a V013 fez na Fase 1. Nenhum comportamento das tarefas
-- 2.2 a 2.7 nasce aqui: encargos, confirmação, renegociação e
-- cancelamento entram nas PRs das suas tarefas.
--
--   configuracao_regua: prazo de cancelamento (E5, sugestão
--     90 dias) e percentuais de encargos (E3, sugestões multa
--     2% e juros 1% ao mês), versionados como os demais
--     prazos. Linhas existentes e novas nascem com as
--     sugestões pelo DEFAULT.
--   contrato: modo de aplicação dos estágios duros (E2) e
--     adiamento de efeito em fim de semana (E7). Contrato
--     existente nasce 'automatico' — o comportamento que já
--     está no ar desde a tarefa 0.7 — e nenhum contrato muda
--     de comportamento por deploy; a sugestão 'manual' para
--     contratos novos é ligada no cadastro na tarefa 2.6.
--     Adiamento nasce desligado, como fechado na E7.
--   titulo: status 'renegociado' (tarefa 2.7) e
--     titulo_origem_id para a cadeia da renegociação (E4).
--   baixa: decomposição do abatimento juros/multa/principal
--     (E3, tarefa 2.2). NULL = baixa sem decomposição
--     registrada (todas as baixas anteriores a esta fase).
--   confirmacao_estagio: estágio duro aplicado confirmado
--     pelo vendedor (E1/E2, tarefa 2.6) — o calculado nunca
--     é gravado; grava-se só o aplicado, com autor, data,
--     motivo e encerramento.
--   evento_trilha: tipos de evento da seção 4.7 da spec.
--
-- Nenhuma licença, vigência, título ou baixa existente muda
-- de valor ou de significado. Idempotente no padrão do
-- projeto (IF NOT EXISTS), embora o DbUp já ignore scripts
-- aplicados.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TABLE IF EXISTS confirmacao_estagio;
--   ALTER TABLE configuracao_regua
--     DROP COLUMN IF EXISTS dias_ate_cancelamento,
--     DROP COLUMN IF EXISTS multa_percentual,
--     DROP COLUMN IF EXISTS juros_mensal_percentual;
--   ALTER TABLE contrato
--     DROP COLUMN IF EXISTS modo_aplicacao_estagios,
--     DROP COLUMN IF EXISTS adiar_efeito_fim_semana;
--   ALTER TABLE titulo DROP COLUMN IF EXISTS titulo_origem_id;
--   ALTER TABLE baixa
--     DROP COLUMN IF EXISTS valor_juros_centavos,
--     DROP COLUMN IF EXISTS valor_multa_centavos,
--     DROP COLUMN IF EXISTS valor_principal_centavos;
--   (os CHECK de titulo.status e evento_trilha.tipo_evento
--    voltam ao conjunto anterior apenas se nenhum título
--    'renegociado' nem evento novo tiver sido gravado)
-- =========================================================

-- ---------------------------------------------------------
-- configuracao_regua — cancelamento (E5) e encargos (E3)
-- ---------------------------------------------------------
ALTER TABLE configuracao_regua
    ADD COLUMN IF NOT EXISTS dias_ate_cancelamento INTEGER NOT NULL DEFAULT 90
        CHECK (dias_ate_cancelamento > 0),
    ADD COLUMN IF NOT EXISTS multa_percentual NUMERIC(5,2) NOT NULL DEFAULT 2
        CHECK (multa_percentual >= 0),
    ADD COLUMN IF NOT EXISTS juros_mensal_percentual NUMERIC(5,2) NOT NULL DEFAULT 1
        CHECK (juros_mensal_percentual >= 0);

COMMENT ON COLUMN configuracao_regua.dias_ate_cancelamento IS
    'Dias de atraso do título mais antigo em aberto até o estágio 5 (cancelado), decisão E5. Sugestão pré-selecionada: 90. Cancelamento sempre pede confirmação do vendedor, mesmo no modo automático (E2).';
COMMENT ON COLUMN configuracao_regua.multa_percentual IS
    'Multa percentual sobre o saldo vencido, decisão E3. Sugestão pré-selecionada: 2%. Escolha do vendedor no contrato; 0 desliga a multa.';
COMMENT ON COLUMN configuracao_regua.juros_mensal_percentual IS
    'Juros mensais percentuais pro rata por dia de atraso sobre o saldo, decisão E3. Sugestão pré-selecionada: 1% ao mês. Escolha do vendedor no contrato; 0 desliga os juros.';

-- ---------------------------------------------------------
-- contrato — modo de aplicação (E2) e fim de semana (E7)
-- ---------------------------------------------------------
ALTER TABLE contrato
    ADD COLUMN IF NOT EXISTS modo_aplicacao_estagios VARCHAR(20) NOT NULL DEFAULT 'automatico'
        CHECK (modo_aplicacao_estagios IN ('manual', 'automatico')),
    ADD COLUMN IF NOT EXISTS adiar_efeito_fim_semana BOOLEAN NOT NULL DEFAULT FALSE;

COMMENT ON COLUMN contrato.modo_aplicacao_estagios IS
    'Aplicação dos estágios duros 3/4/5 (decisão E2): manual = efeito só com confirmação do vendedor; automatico = aplicado acompanha o calculado. Existentes mantêm o automático da tarefa 0.7; a sugestão manual para contratos novos entra no cadastro na tarefa 2.6. Estágio 5 sempre confirma.';
COMMENT ON COLUMN contrato.adiar_efeito_fim_semana IS
    'Adiamento do efeito dos estágios 3/4/5 para o próximo dia útil (decisão E7). Escolha do vendedor, sugestão desligada: ligado, adia só o efeito, sem mudar estágio calculado nem encargos.';

-- ---------------------------------------------------------
-- titulo — renegociado e cadeia de origem (E4, tarefa 2.7)
-- ---------------------------------------------------------
ALTER TABLE titulo
    ADD COLUMN IF NOT EXISTS titulo_origem_id UUID REFERENCES titulo(id);

ALTER TABLE titulo
    DROP CONSTRAINT IF EXISTS titulo_status_check;

ALTER TABLE titulo
    ADD CONSTRAINT titulo_status_check
    CHECK (status IN ('aberto', 'baixado', 'vencido', 'cancelado',
                      'renegociado'));

COMMENT ON COLUMN titulo.titulo_origem_id IS
    'Título original do qual este nasceu por renegociação (decisão E4). O original fica com status renegociado, nunca apagado nem baixado; a cadeia original -> acordo fica visível.';

-- ---------------------------------------------------------
-- baixa — decomposição do abatimento (E3, tarefa 2.2)
-- ---------------------------------------------------------
ALTER TABLE baixa
    ADD COLUMN IF NOT EXISTS valor_juros_centavos BIGINT
        CHECK (valor_juros_centavos IS NULL OR valor_juros_centavos >= 0),
    ADD COLUMN IF NOT EXISTS valor_multa_centavos BIGINT
        CHECK (valor_multa_centavos IS NULL OR valor_multa_centavos >= 0),
    ADD COLUMN IF NOT EXISTS valor_principal_centavos BIGINT
        CHECK (valor_principal_centavos IS NULL OR valor_principal_centavos >= 0);

COMMENT ON COLUMN baixa.valor_principal_centavos IS
    'Decomposição do abatimento da baixa (decisão E3): parcial abate juros, depois multa, depois principal. NULL nas baixas anteriores à Fase 2, sem decomposição registrada.';

-- ---------------------------------------------------------
-- confirmacao_estagio — estágio duro aplicado (E1/E2, 2.6)
-- ---------------------------------------------------------
CREATE TABLE IF NOT EXISTS confirmacao_estagio (
    id                        UUID         PRIMARY KEY DEFAULT uuid_generate_v4(),
    contrato_id               UUID         NOT NULL REFERENCES contrato(id),
    estagio                   INTEGER      NOT NULL CHECK (estagio BETWEEN 3 AND 5),
    confirmado_por_usuario_id UUID         REFERENCES usuario(id),
    confirmado_em             TIMESTAMPTZ  NOT NULL DEFAULT now(),
    motivo                    TEXT         NOT NULL,
    encerrado_em              TIMESTAMPTZ,
    encerrado_motivo          TEXT
);

COMMENT ON TABLE confirmacao_estagio IS
    'Estágio duro (3 restrito, 4 suspenso, 5 cancelado) aplicado e confirmado pelo vendedor (decisões E1/E2). O estágio calculado nunca é gravado; grava-se só o aplicado, com autor, data e motivo. Baixa, renegociação ou reversão encerra a confirmação (encerrado_em).';

CREATE INDEX IF NOT EXISTS idx_confirmacao_estagio_contrato
    ON confirmacao_estagio(contrato_id);

-- ---------------------------------------------------------
-- evento_trilha — tipos da Fase 2 (seção 4.7)
-- ---------------------------------------------------------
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
                           'estagio_revertido_baixa'));
