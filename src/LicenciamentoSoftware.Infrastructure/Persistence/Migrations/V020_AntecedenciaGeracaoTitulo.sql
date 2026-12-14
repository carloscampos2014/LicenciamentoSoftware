-- =========================================================
-- V020 - Módulo financeiro, Fase 3 (tarefa 3.1)
-- Spec: docs/spec-fase-3-cobranca-faturas.md (decisões F1/F2
-- fechadas em 14/12/2026, issue #290)
--
-- Antecedência da geração automática do título do próximo
-- período, gravada no contrato: escolha do vendedor entre 10
-- e 5 dias, com 10 pré-selecionado (F2). A automação em si é
-- job da plataforma para todos os contratos, sem interruptor
-- do vendedor (F1) — por isso NÃO existe coluna liga/desliga
-- aqui; o que o vendedor escolhe é só a antecedência.
--
-- Contratos existentes nascem na coluna com o padrão de 10
-- dias e entram no mesmo regime no deploy, sem período de
-- "só quem ligou". Nenhum contrato, título, baixa, licença
-- ou vigência existente muda de valor ou de significado.
-- Aditiva e idempotente no padrão do projeto, embora o DbUp
-- já ignore scripts aplicados.
--
-- As tabelas fatura/aviso_cobranca propostas na spec (4.3)
-- são das tarefas 3.4/3.3 e entram nas migrações delas;
-- esta V020 é só a antecedência da 3.1.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP INDEX IF EXISTS idx_contrato_geracao_automatica;
--   ALTER TABLE contrato
--     DROP COLUMN IF EXISTS antecedencia_geracao_dias;
--   (o rollback apaga a antecedência escolhida; sem a coluna
--    o job da 3.1 não pode rodar — desligar o job recorrente
--    antes, no Hangfire)
-- =========================================================

ALTER TABLE contrato
    ADD COLUMN IF NOT EXISTS antecedencia_geracao_dias INTEGER
        NOT NULL DEFAULT 10
        CHECK (antecedencia_geracao_dias IN (5, 10));

COMMENT ON COLUMN contrato.antecedencia_geracao_dias IS
    'Antecedência, em dias, da geração automática do título do próximo período (decisão F2): escolha do vendedor entre 10 (pré-selecionado e padrão dos contratos existentes) e 5. A automação é job da plataforma para todos, sem interruptor do vendedor (decisão F1).';

-- Varredura diária do job em lotes por id: só assinatura não
-- cancelada/encerrada entra (compra única nunca gera, F2).
CREATE INDEX IF NOT EXISTS idx_contrato_geracao_automatica
    ON contrato(id)
    WHERE tipo = 'assinatura'
      AND status NOT IN ('cancelado', 'encerrado');
