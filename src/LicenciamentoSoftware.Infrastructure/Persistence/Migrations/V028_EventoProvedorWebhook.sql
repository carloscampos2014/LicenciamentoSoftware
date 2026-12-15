-- =========================================================
-- V028 - Módulo financeiro, Fase 4 (tarefa 4.4)
-- Spec: docs/spec-fase-4-pix-conciliacao.md (issue #299)
-- Decisão G4 fechada por Carlos em 15/12/2026.
--
-- Webhook do provedor com assinatura validada e
-- repetição sem duplicar: cada notificação recebida
-- vira uma linha em evento_provedor — válida,
-- rejeitada ou com a consulta ao provedor falhando.
-- A chave_evento única é a trava contra duplicar: o
-- mesmo evento entregue N vezes grava uma vez só e
-- produz um efeito só. Evento rejeitado tem chave
-- própria (com a assinatura no cálculo), para uma
-- tentativa forjada não bloquear a entrega legítima
-- do mesmo evento depois.
--
-- A notificação traz só o id do recurso: valor,
-- estado e transação gravados aqui vêm da consulta
-- à API do provedor com a credencial do vendedor
-- dono da cobrança, nunca do corpo do webhook (G4).
-- Nenhum corpo cru nem credencial mora nesta tabela.
--
-- Fronteira da tarefa: 4.4 registra, valida e
-- atualiza o estado da cobrança; a baixa automática
-- (tolerância de R$ 1,00, G5), a reversão de
-- estorno (G6) e a fila de divergências são as
-- tarefas 4.5/4.7 — evento pago fica
-- 'paga_aguardando_baixa' para a conciliação
-- consumir. O critério da issue ("mesmo evento 2
-- vezes baixa 1 vez só") se fecha na 4.5 sobre esta
-- trava; aqui o mesmo evento já produz um registro
-- e um efeito só.
--
-- Só a parte da 4.4 da V026 proposta na spec: a fila
-- de conciliação é a 4.7. Tipos de trilha novos:
-- webhook recebido/rejeitado (spec 4.7).
--
-- Aditiva e idempotente no padrão do projeto, embora
-- o DbUp já ignore scripts aplicados. Nenhum
-- contrato, título, fatura ou baixa existente muda.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TABLE IF EXISTS evento_provedor;
--   Restaurar o CHECK de evento_trilha sem os tipos
--   webhook_provedor_* só é possível se ainda não
--   houver evento de webhook gravado; com eventos,
--   eles precisam continuar aceitos — a trilha é
--   imutável e o histórico não se apaga para desfazer
--   a migração. O rollback apaga o registro de
--   eventos recebidos; cobrança paga continua paga
--   na cobranca_pix e a conferência (4.6) reconstrói
--   o resto consultando o provedor.
-- =========================================================

CREATE TABLE IF NOT EXISTS evento_provedor (
    id                              UUID PRIMARY KEY
        DEFAULT uuid_generate_v4(),
    provedor                        VARCHAR(30) NOT NULL
        DEFAULT 'mercado_pago'
        CHECK (provedor IN ('mercado_pago')),
    -- Trava contra duplicar: uma linha por evento.
    -- Válido: provedor + id do evento (ou recurso +
    -- tipo + instante da assinatura). Rejeitado:
    -- hash com a assinatura, para a tentativa
    -- forjada não consumir a chave do evento legítimo.
    chave_evento                    VARCHAR(200) NOT NULL,
    id_evento_provedor              VARCHAR(120),
    id_recurso_provedor             VARCHAR(120),
    tipo                            VARCHAR(60),
    assinatura_valida               BOOLEAN NOT NULL,
    -- Dono identificado pela cobrança (id do recurso
    -- na cobranca_pix). Nulo quando o recurso é
    -- desconhecido ou ambíguo: nada vaza na resposta.
    id_cliente                      UUID
        REFERENCES cliente(id),
    cobranca_pix_id                 UUID
        REFERENCES cobranca_pix(id),
    ambiente                        VARCHAR(10)
        CHECK (ambiente IS NULL
               OR ambiente IN ('teste', 'producao')),
    -- O que a consulta ao provedor respondeu (nunca o
    -- corpo do webhook): estado traduzido, valor da
    -- cobrança, valor pago e id da transação — a
    -- matéria-prima da baixa (4.5) e da fila (4.7).
    estado_provedor                 VARCHAR(20),
    valor_cobranca_provedor_centavos BIGINT
        CHECK (valor_cobranca_provedor_centavos IS NULL
               OR valor_cobranca_provedor_centavos >= 0),
    valor_pago_centavos             BIGINT
        CHECK (valor_pago_centavos IS NULL
               OR valor_pago_centavos >= 0),
    id_transacao_provedor           VARCHAR(120),
    resultado                       VARCHAR(40) NOT NULL
        CHECK (resultado IN ('paga_aguardando_baixa',
                             'sem_pagamento',
                             'expirada',
                             'cancelada',
                             'estorno_registrado',
                             'estado_desconhecido',
                             'aguardando_conciliacao',
                             'consulta_falhou',
                             'rejeitado')),
    motivo                          VARCHAR(500),
    recebido_em                     TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    processado_em                   TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    CONSTRAINT uq_evento_provedor_chave
        UNIQUE (chave_evento)
);

COMMENT ON TABLE evento_provedor IS
    'Webhook do provedor Pix recebido (Fase 4, tarefa 4.4, decisão G4): assinatura validada com o segredo do dono da cobrança, detalhe consultado na API do provedor antes de qualquer efeito, chave única contra duplicar. A baixa automática é a tarefa 4.5; aqui o evento pago fica aguardando a conciliação.';

CREATE INDEX IF NOT EXISTS idx_evento_provedor_cobranca
    ON evento_provedor(cobranca_pix_id, recebido_em);
CREATE INDEX IF NOT EXISTS idx_evento_provedor_vendedor
    ON evento_provedor(id_cliente, recebido_em);
CREATE INDEX IF NOT EXISTS idx_evento_provedor_resultado
    ON evento_provedor(resultado, recebido_em);

-- Tipos de evento do webhook (spec 4.7), preservando
-- todos os tipos que a V027 já aceitava.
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
                           'webhook_provedor_rejeitado'));
