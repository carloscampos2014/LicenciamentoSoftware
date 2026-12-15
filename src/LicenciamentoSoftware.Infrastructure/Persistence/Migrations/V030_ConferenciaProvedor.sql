-- =========================================================
-- V030 - Módulo financeiro, Fase 4 (tarefa 4.6)
-- Spec: docs/spec-fase-4-pix-conciliacao.md (issue #301)
-- Decisão G4 fechada por Carlos em 15/12/2026.
--
-- Conferência periódica com o provedor: o job diário
-- consulta as cobranças Pix recentes e concilia pela
-- mesma rotina da baixa automática (4.5) — é a
-- reserva do webhook, sem segundo caminho. O botão
-- "consultar agora" da tela de faturas chama a mesma
-- consulta para uma cobrança.
--
-- Nenhuma tabela nova: a consulta grava evento em
-- evento_provedor (tipo 'conferencia_periodica' ou
-- 'consulta_manual', assinatura não aplicável) e o
-- resultado é o mesmo da conciliação da 4.5. Esta
-- migração só acrescenta o tipo de trilha
-- 'conferencia_provedor' (spec 4.7) e o índice da
-- varredura do job, preservando todos os tipos que
-- a V029 já aceitava.
--
-- Aditiva e idempotente no padrão do projeto, embora
-- o DbUp já ignore scripts aplicados. Nenhuma
-- cobrança, evento ou baixa existente muda de valor.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP INDEX IF EXISTS idx_cobranca_pix_conferencia;
--   Restaurar o CHECK de evento_trilha sem o tipo
--   'conferencia_provedor' só é possível se ainda não
--   houver trilha de conferência gravada; com ela,
--   precisa continuar aceito — a trilha é imutável e
--   o histórico não se apaga para desfazer a migração.
-- =========================================================

-- Varredura do job de conferência: cobranças com id
-- no provedor por estado e validade (janelas de 30
-- dias para pagamento e 90 para estorno, na consulta).
CREATE INDEX IF NOT EXISTS idx_cobranca_pix_conferencia
    ON cobranca_pix(estado, validade_ate)
    WHERE id_provedor IS NOT NULL;

-- Tipo de evento da conferência (spec 4.7),
-- preservando todos os tipos que a V029 já aceitava.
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
                           'fatura_substituta',
                           'fatura_pdf_baixado',
                           'fatura_reenviada',
                           'fatura_referencia_fiscal',
                           'credencial_provedor_cadastrada',
                           'credencial_provedor_substituida',
                           'credencial_provedor_removida',
                           'credencial_provedor_testada',
                           'ambiente_provedor_alterado',
                           'cobranca_pix_criada',
                           'cobranca_pix_cancelada',
                           'cobranca_pix_expirada',
                           'cobranca_pix_falha',
                           'webhook_provedor_recebido',
                           'webhook_provedor_rejeitado',
                           'baixa_automatica',
                           'divergencia_conciliacao',
                           'baixa_revertida_automatica',
                           'conferencia_provedor'));
