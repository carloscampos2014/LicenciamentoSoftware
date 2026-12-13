-- =========================================================
-- V017 - Módulo financeiro, Fase 2 (tarefa 2.4)
-- Spec: docs/spec-fase-2-regua-inadimplencia.md (seção 2.4,
-- decisão 0.3/B1; troca de máquina confirmada por Carlos em
-- 13/12/2026: não conta como instalação nova)
--
-- Efeito por instalação: do estágio 2 (tolerância) da régua
-- em diante, a plataforma recusa registrar máquina adicional
-- enquanto o título que manda estiver vencido. A troca de
-- máquina gratuita continua permitida: liberar uma instalação
-- gera um crédito de troca que o registro seguinte consome,
-- uma vez só, sem passar da quantidade contratada — é o
-- mesmo posto em outra máquina, não uma instalação a mais.
--
--   * troca_disponivel nasce FALSE para todo registro
--     existente, inclusive os já liberados antes desta
--     migração: liberação antiga não vira crédito retroativo,
--     porque ela pode já ter sido substituída. O crédito só
--     nasce de liberação feita depois da V017.
--   * o consumo acontece na mesma transação serializável do
--     registro da nova instalação; crédito consumido não
--     volta, e cada liberação gera no máximo um crédito.
--
-- Nenhum dado existente muda de valor ou de significado:
-- instalação ativa segue ativa, liberada segue liberada.
--
-- Rollback documentado (manual, apenas se necessário):
--   ALTER TABLE licenca_instalacao_registrada
--       DROP COLUMN IF EXISTS troca_disponivel;
-- Só é seguro com o código da tarefa 2.4 fora do ar — com ele
-- no ar, liberar e registrar instalação quebram sem a coluna.
-- =========================================================

ALTER TABLE licenca_instalacao_registrada
    ADD COLUMN IF NOT EXISTS troca_disponivel BOOLEAN NOT NULL DEFAULT FALSE;

COMMENT ON COLUMN licenca_instalacao_registrada.troca_disponivel IS
    'Crédito de troca de máquina (decisão 0.3/B1, tarefa 2.4): TRUE quando a instalação foi liberada e o posto ainda não foi substituído; o registro seguinte consome o crédito uma vez só e não conta como instalação nova para a recusa por inadimplência a partir do estágio 2.';
