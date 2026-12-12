-- =========================================================
-- V014 - Módulo financeiro, Fase 1 (tarefa 1.5)
-- Spec: docs/spec-fase-1-nucleo-financeiro.md (seção 1.5, D6)
--
-- Ampliação e redução de quantidade (decisão 0.3/D6):
-- ampliação libera o uso na hora (quantidade_contratada e a
-- quantidade da licença sobem no registro; a cobrança segue a
-- regra gravada no contrato — A2 próximo título ou A1 título
-- pro-rata, tipo que a V012 já prevê em titulo.tipo).
-- Redução só vale do período seguinte, no uso e na cobrança:
-- fica registrada como quantidade_pendente e entra quando o
-- próximo título é gerado, sem recalcular período já pago nem
-- título já gerado.
--
-- Migração ADITIVA sobre a V013: só acrescenta uma coluna
-- anulável em contrato. Nenhuma licença existente é alterada
-- e nenhum dado existente muda de significado. Idempotente no
-- padrão do projeto (IF NOT EXISTS), embora o DbUp já ignore
-- scripts aplicados.
--
-- Rollback documentado (manual, apenas se necessário):
--   ALTER TABLE contrato DROP COLUMN IF EXISTS quantidade_pendente;
-- =========================================================

ALTER TABLE contrato
    ADD COLUMN IF NOT EXISTS quantidade_pendente INTEGER
        CHECK (quantidade_pendente IS NULL OR quantidade_pendente > 0);

COMMENT ON COLUMN contrato.quantidade_pendente IS
    'Redução de quantidade registrada e ainda não vigente (decisão D6): entra no uso e na cobrança quando o próximo título é gerado. NULL = nenhuma redução pendente. Ampliação não usa esta coluna — vale na hora.';
