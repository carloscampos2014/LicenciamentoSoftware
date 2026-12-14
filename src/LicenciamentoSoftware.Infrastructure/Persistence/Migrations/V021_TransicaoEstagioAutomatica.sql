-- =========================================================
-- V021 - Módulo financeiro, Fase 3 (tarefa 3.2)
-- Spec: docs/spec-fase-3-cobranca-faturas.md (decisões F1/F7
-- fechadas em 14/12/2026, issue #291)
--
-- Detecção automática dos estágios 1 (vencido) e 2
-- (tolerância): o estágio continua calculado na leitura
-- (E1); o job diário detecta a transição e grava na trilha
-- existente com origem automática (spec 4.5), deixando o
-- marco de aviso registrado para a tarefa 3.3. A trilha é
-- o registro da detecção — nenhuma tabela nova nesta
-- tarefa (a aviso_cobranca proposta na spec 4.3 é da 3.3).
--
-- O que esta migração faz, e só isto:
--   1) evento_trilha aceita o tipo 'transicao_estagio',
--      preservando todos os tipos que a V015 já aceitava;
--   2) índice parcial para a varredura diária e para a
--      conferência de idempotência por episódio (contrato,
--      título, ordem de registro).
--
-- Nenhum contrato, título, baixa, licença ou vigência
-- existente muda de valor ou de significado. Aditiva e
-- idempotente no padrão do projeto, embora o DbUp já
-- ignore scripts aplicados.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP INDEX IF EXISTS idx_evento_trilha_transicao_estagio;
--   -- Restaurar o CHECK sem 'transicao_estagio' (lista da
--   -- V015) só é possível se ainda não houver evento desse
--   -- tipo gravado; com transições já registradas, o tipo
--   -- precisa continuar aceito — a trilha é imutável e o
--   -- histórico não se apaga para desfazer a migração.
--   -- Desligar antes o job recorrente no Hangfire.
-- =========================================================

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
                           'transicao_estagio'));

-- Varredura diária da detecção e idempotência por episódio:
-- só os eventos de transição, por contrato/título na ordem
-- em que foram registrados.
CREATE INDEX IF NOT EXISTS idx_evento_trilha_transicao_estagio
    ON evento_trilha(contrato_id, titulo_id, criado_em)
    WHERE tipo_evento = 'transicao_estagio';
