-- =========================================================
-- V024 - Módulo financeiro, Fase 3 (tarefa 3.5)
-- Spec: docs/spec-fase-3-cobranca-faturas.md (decisões
-- F4/F6 fechadas em 14/12/2026, issue #294)
--
-- Entrega da fatura em PDF: anexada ao e-mail de aviso,
-- baixada pelo vendedor para envio manual (ex.:
-- WhatsApp) ou reenviada por e-mail pela tela — sem
-- link público, sem endpoint público e sem login do
-- cliente final (F4). O PDF é gerado sob demanda a
-- partir da fotografia da fatura, sem arquivo guardado
-- (F6): nenhuma tabela ou coluna nova para o arquivo.
--
-- O que esta migração faz é só abrir a trilha para os
-- dois eventos da entrega manual (spec 4.5):
-- 'fatura_pdf_baixado' (download pelo vendedor) e
-- 'fatura_reenviada' (reenvio manual por e-mail, com
-- resultado enviado/falhou nos dados do evento). O
-- primeiro envio registrado — aviso automático
-- enviado ou reenvio manual com sucesso — marca a
-- passagem de emitida para enviada na leitura, sem
-- gravar status na fatura (spec 3.5/4.2).
--
-- Aditiva e idempotente no padrão do projeto, embora o
-- DbUp já ignore scripts aplicados. Preserva todos os
-- tipos que a V023 já aceitava; nenhuma fatura,
-- contrato, título ou aviso existente muda.
--
-- Rollback documentado (manual, apenas se necessário):
--   Restaurar o CHECK sem os tipos novos (lista da
--   V023) só é possível se ainda não houver evento
--   fatura_pdf_baixado/fatura_reenviada gravado; com
--   entregas já registradas, os tipos precisam
--   continuar aceitos — a trilha é imutável e o
--   histórico não se apaga para desfazer a migração.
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
                           'transicao_estagio',
                           'aviso_cobranca',
                           'cliente_final_avisos',
                           'fatura_emitida',
                           'fatura_substituta',
                           'fatura_pdf_baixado',
                           'fatura_reenviada'));
