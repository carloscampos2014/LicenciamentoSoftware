-- =========================================================
-- V032 - Módulo financeiro, Fase 5 (tarefa 5.4)
-- Spec: docs/spec-fase-5-carteira-indicadores-automacao.md
-- (issue #306; decisão H2 fechada por Carlos em
-- 16/12/2026)
--
-- Estágios 3 (restrito) e 4 (suspenso) automáticos para
-- TODOS os vendedores, sem flag nem interruptor — a parte
-- da issue #306 que pedia flag própria por vendedor fica
-- substituída pela H2, no mesmo desenho da F1 (automação
-- é job da plataforma). Quem aplica é o job diário das
-- 00:55 America/Sao_Paulo, depois da conferência no
-- provedor (00:50) e antes dos avisos (01:00), nunca
-- antes do aviso de tolerância tentado (tarefa 3.3).
-- Cancelamento (5) continua sempre com clique e motivo
-- do vendedor (H5) — nenhum job cancela contrato.
--
-- O que esta migração faz, e só isto:
--   1) confirmacao_estagio ganha origem ('vendedor' nas
--      gravações existentes e no cancelamento confirmado;
--      'automatica' na aplicação dos estágios 3/4 pelo
--      job) e titulo_id (o título que mandou na régua
--      quando a aplicação foi automática; nulo no
--      cancelamento confirmado pelo vendedor);
--   2) evento_trilha aceita 'estagio_aplicado_automatico',
--      preservando todos os tipos que a V031 já aceitava.
--
-- Nenhum contrato, título, baixa, licença ou vigência
-- existente muda de valor ou de significado; o modo
-- manual/automático gravado no contrato continua gravado
-- (histórico exposto na API), só não decide mais os
-- estágios 3 e 4. Aditiva e idempotente no padrão do
-- projeto, embora o DbUp já ignore scripts aplicados.
--
-- Rollback documentado (manual, apenas se necessário):
--   -- Desligar antes o job recorrente
--   -- 'aplicar-estagios-automaticos' no Hangfire.
--   ALTER TABLE confirmacao_estagio
--       DROP COLUMN IF EXISTS origem,
--       DROP COLUMN IF EXISTS titulo_id;
--   -- Restaurar o CHECK sem o tipo novo (lista da V031)
--   -- só é possível se ainda não houver evento
--   -- 'estagio_aplicado_automatico' gravado; com ele, o
--   -- tipo precisa continuar aceito — a trilha é
--   -- imutável e o histórico não se apaga para desfazer
--   -- a migração.
-- =========================================================

-- ---------------------------------------------------------
-- confirmacao_estagio — origem da aplicação (5.4, H2)
-- ---------------------------------------------------------
ALTER TABLE confirmacao_estagio
    ADD COLUMN IF NOT EXISTS origem VARCHAR(20) NOT NULL
        DEFAULT 'vendedor'
        CHECK (origem IN ('vendedor', 'automatica')),
    ADD COLUMN IF NOT EXISTS titulo_id UUID
        REFERENCES titulo(id);

COMMENT ON COLUMN confirmacao_estagio.origem IS
    'Quem gravou o estágio aplicado: vendedor (cancelamento confirmado, tarefa 2.6/H5) ou automatica (job das 00:55 aplicando restrito/suspenso para todos, tarefa 5.4/H2, sem flag do vendedor).';
COMMENT ON COLUMN confirmacao_estagio.titulo_id IS
    'Título que mandou na régua quando a aplicação foi automática (tarefa 5.4); nulo no cancelamento confirmado pelo vendedor.';

-- Tipo de trilha da aplicação automática (spec 4.5),
-- preservando todos os tipos que a V031 já aceitava.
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
                           'conferencia_provedor',
                           'divergencia_resolvida',
                           'credito_registrado',
                           'credito_aplicado',
                           'estagio_aplicado_automatico'));
