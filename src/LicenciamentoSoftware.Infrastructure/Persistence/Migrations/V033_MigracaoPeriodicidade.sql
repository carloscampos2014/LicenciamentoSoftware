-- =========================================================
-- V033 - Módulo financeiro, Fase 5 (tarefa 5.6)
-- Spec: docs/spec-fase-5-carteira-indicadores-automacao.md
-- (issue #308; decisão H7 fechada por Carlos em
-- 16/12/2026; leituras A5/A6)
--
-- Campanha de migração de periodicidade (ex.: mensal
-- para anual com desconto): a plataforma lista os
-- contratos elegíveis dos dados reais e aplica a troca
-- só do período seguinte; quem define o desconto e
-- comunica a oferta é o vendedor — nenhum envio de
-- campanha dentro da plataforma.
--
-- O mecanismo é o mesmo da redução de quantidade
-- pendente (tarefa 1.5, decisão D6): a troca fica
-- registrada como pendente no contrato e entra quando
-- o próximo título é gerado (botão manual ou job
-- automático, igual nos dois), sem recalcular período
-- pago nem título já gerado. O desconto vira o novo
-- preço do período seguinte no próprio contrato, com
-- trilha do valor antigo, do novo e do motivo
-- "migração de periodicidade" — sem tabela de
-- campanha (leitura A6).
--
-- O que esta migração faz, e só isto:
--   1) contrato ganha a troca pendente
--      (periodicidade_pendente,
--      preco_unitario_pendente_centavos e
--      desconto_pendente_percentual; nulos = nenhuma
--      troca registrada);
--   2) contrato ganha a âncora do ciclo vigente
--      (inicio_ciclo_atual: início do primeiro período
--      já na periodicidade nova, gravado quando a troca
--      entra no título; nulo = ciclos andam da
--      data_inicio, como sempre) e os termos do ciclo
--      anterior (periodicidade_anterior,
--      valor_periodo_anterior_centavos e
--      inicio_ciclo_anterior), para a receita prevista
--      (tarefa 5.1) projetar os meses antes da virada
--      com os termos antigos e os seguintes com os
--      novos, sem reescrever o passado;
--   3) evento_trilha aceita 'migracao_periodicidade',
--      preservando todos os tipos que a V032 já
--      aceitava.
--
-- Nenhum contrato, título, baixa, licença ou vigência
-- existente muda de valor ou de significado; contrato
-- sem troca registrada continua exatamente como está.
-- Aditiva e idempotente no padrão do projeto, embora o
-- DbUp já ignore scripts aplicados.
--
-- Rollback documentado (manual, apenas se necessário):
--   ALTER TABLE contrato
--       DROP COLUMN IF EXISTS periodicidade_pendente,
--       DROP COLUMN IF EXISTS
--           preco_unitario_pendente_centavos,
--       DROP COLUMN IF EXISTS
--           desconto_pendente_percentual,
--       DROP COLUMN IF EXISTS inicio_ciclo_atual,
--       DROP COLUMN IF EXISTS periodicidade_anterior,
--       DROP COLUMN IF EXISTS
--           valor_periodo_anterior_centavos,
--       DROP COLUMN IF EXISTS inicio_ciclo_anterior;
--   -- Restaurar o CHECK sem o tipo novo (lista da
--   -- V032) só é possível se ainda não houver evento
--   -- 'migracao_periodicidade' gravado; com ele, o
--   -- tipo precisa continuar aceito — a trilha é
--   -- imutável e o histórico não se apaga para
--   -- desfazer a migração.
-- =========================================================

-- ---------------------------------------------------------
-- contrato — troca de periodicidade pendente (5.6, H7)
-- ---------------------------------------------------------
ALTER TABLE contrato
    ADD COLUMN IF NOT EXISTS periodicidade_pendente VARCHAR(20)
        CHECK (periodicidade_pendente IN
               ('mensal', 'trimestral', 'quadrimestral',
                'semestral', 'anual')),
    ADD COLUMN IF NOT EXISTS preco_unitario_pendente_centavos BIGINT
        CHECK (preco_unitario_pendente_centavos > 0),
    ADD COLUMN IF NOT EXISTS desconto_pendente_percentual NUMERIC(5,2)
        CHECK (desconto_pendente_percentual >= 0
               AND desconto_pendente_percentual <= 100),
    ADD COLUMN IF NOT EXISTS inicio_ciclo_atual DATE,
    ADD COLUMN IF NOT EXISTS periodicidade_anterior VARCHAR(20)
        CHECK (periodicidade_anterior IN
               ('mensal', 'trimestral', 'quadrimestral',
                'semestral', 'anual')),
    ADD COLUMN IF NOT EXISTS valor_periodo_anterior_centavos BIGINT
        CHECK (valor_periodo_anterior_centavos >= 0),
    ADD COLUMN IF NOT EXISTS inicio_ciclo_anterior DATE;

COMMENT ON COLUMN contrato.periodicidade_pendente IS
    'Troca de periodicidade registrada e ainda não vigente (Fase 5, tarefa 5.6, decisão H7): entra no uso e na cobrança quando o próximo título é gerado, sem mudar título já gerado. NULL = nenhuma troca pendente.';
COMMENT ON COLUMN contrato.preco_unitario_pendente_centavos IS
    'Novo preço unitário MENSAL da troca pendente, em centavos (leitura A6: o desconto do vendedor vira o novo preço no próprio contrato). Valor do período seguinte = quantidade x este unitário x meses da periodicidade pendente x (1 - desconto pendente).';
COMMENT ON COLUMN contrato.desconto_pendente_percentual IS
    'Desconto percentual que acompanha o novo preço da troca pendente (tarefa 5.6); gravado junto, nunca presumido.';
COMMENT ON COLUMN contrato.inicio_ciclo_atual IS
    'Início do primeiro período já na periodicidade vigente depois de uma troca aplicada (tarefa 5.6): âncora dos ciclos da receita prevista e das renovações. NULL = ciclos andam da data_inicio.';
COMMENT ON COLUMN contrato.periodicidade_anterior IS
    'Periodicidade do ciclo anterior à última troca aplicada (tarefa 5.6), para projetar os meses antes da virada com os termos antigos.';
COMMENT ON COLUMN contrato.valor_periodo_anterior_centavos IS
    'Valor do período do ciclo anterior à última troca aplicada, em centavos (tarefa 5.6).';
COMMENT ON COLUMN contrato.inicio_ciclo_anterior IS
    'Âncora dos ciclos do ciclo anterior à última troca aplicada (tarefa 5.6); NULL = data_inicio.';

-- Tipo de trilha da migração de periodicidade (spec
-- 4.5), preservando todos os tipos que a V032 já
-- aceitava.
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
                           'estagio_aplicado_automatico',
                           'migracao_periodicidade'));
