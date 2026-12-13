-- =========================================================
-- V018 - Módulo financeiro, Fase 2 (tarefa 2.6)
-- Spec: docs/spec-fase-2-regua-inadimplencia.md (decisões
-- E1/E2/E5) + correção do Carlos de 13/12/2026 sobre conta
-- nova.
--
-- 1) confirmacao_estagio ganha a devolução proporcional
--    registrada no cancelamento confirmado (E5): valor a
--    acertar calculado pela plataforma e pago pelo vendedor
--    fora dela. NULL = confirmação que não é cancelamento
--    (ou cancelamento sem devolução registrada).
--
-- 2) cliente.modulo_financeiro_ativo passa a nascer LIGADO
--    para contas novas (correção do Carlos, 13/12/2026, que
--    substitui o "desligado por padrão" da tarefa 0.7/D7 só
--    para conta nova): quem cria conta já vê o menu e as
--    telas do Financeiro, sem UPDATE manual. NENHUMA linha
--    existente é alterada — conta existente mantém o estado
--    atual da flag, ligada ou desligada; a administração da
--    plataforma continua podendo desligar por vendedor.
--
-- Rollback documentado (manual, apenas se necessário):
--   ALTER TABLE confirmacao_estagio
--     DROP COLUMN IF EXISTS devolucao_proporcional_centavos;
--   ALTER TABLE cliente
--     ALTER COLUMN modulo_financeiro_ativo SET DEFAULT FALSE;
--   (o rollback do DEFAULT não desliga conta nenhuma já
--    criada; só volta a nascer desligada)
-- =========================================================

ALTER TABLE confirmacao_estagio
    ADD COLUMN IF NOT EXISTS devolucao_proporcional_centavos BIGINT
        CHECK (devolucao_proporcional_centavos IS NULL
               OR devolucao_proporcional_centavos >= 0);

COMMENT ON COLUMN confirmacao_estagio.devolucao_proporcional_centavos IS
    'Devolução proporcional registrada no cancelamento confirmado (decisões 0.4/E5): valor a acertar calculado pela plataforma, pago pelo vendedor fora dela. NULL fora do cancelamento.';

ALTER TABLE cliente
    ALTER COLUMN modulo_financeiro_ativo SET DEFAULT TRUE;

COMMENT ON COLUMN cliente.modulo_financeiro_ativo IS
    'Flag do módulo financeiro por vendedor. Conta nova nasce ligada (correção do Carlos, 13/12/2026); conta existente mantém o estado atual e a administração da plataforma pode desligar. Desligada: menu some e endpoints respondem 404, sem vazar dado (D7).';
