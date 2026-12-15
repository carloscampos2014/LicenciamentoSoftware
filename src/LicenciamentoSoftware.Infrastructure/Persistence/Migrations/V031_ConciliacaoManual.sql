-- =========================================================
-- V031 - Módulo financeiro, Fase 4 (tarefa 4.7)
-- Spec: docs/spec-fase-4-pix-conciliacao.md (issue #302)
-- Decisões G5/G6 fechadas por Carlos em 15/12/2026;
-- crédito do ponto A6 desenhado nesta tarefa.
--
-- Tela de conciliação manual: a fila que a 4.5 grava
-- e a 4.6 alimenta ganha resolução registrada — quem
-- resolveu, quando, com qual ação e motivo, e qual
-- título/baixa a resolução gerou. Item resolvido sai
-- dos pendentes e continua consultável no histórico;
-- dinheiro recebido nunca some sem resolução.
--
-- Crédito para o título seguinte (A6): fica no
-- contrato (credito_contrato), abate o próximo título
-- quando ele nascer e aparece na trilha dele; não
-- vira conta-corrente do cliente final nem saldo
-- livre para qualquer título/contrato. Excedente
-- acima do próximo título continua pendente no mesmo
-- contrato para o título seguinte.
--
-- Aditiva e idempotente no padrão do projeto, embora
-- o DbUp já ignore scripts aplicados. Nenhum item,
-- baixa ou cobrança existente muda de valor.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TABLE IF EXISTS credito_contrato;
--   ALTER TABLE fila_conciliacao
--       DROP COLUMN IF EXISTS resolucao,
--       DROP COLUMN IF EXISTS resolucao_motivo,
--       DROP COLUMN IF EXISTS resolvido_por,
--       DROP COLUMN IF EXISTS titulo_resolucao_id,
--       DROP COLUMN IF EXISTS baixa_resolucao_id;
--   Restaurar o CHECK de evento_trilha sem os tipos
--   novos só é possível se ainda não houver trilha de
--   resolução/crédito gravada; com ela, precisa
--   continuar aceita — a trilha é imutável e o
--   histórico não se apaga para desfazer a migração.
-- =========================================================

-- ---------------------------------------------------------
-- fila_conciliacao — resolução registrada (4.7)
-- ---------------------------------------------------------
ALTER TABLE fila_conciliacao
    ADD COLUMN IF NOT EXISTS resolucao VARCHAR(40)
        CHECK (resolucao IS NULL OR resolucao IN (
            'vincular_titulo',
            'baixar_parcial',
            'credito_proximo_titulo',
            'devolver',
            'cancelar_baixa',
            'confirmar')),
    ADD COLUMN IF NOT EXISTS resolucao_motivo TEXT,
    ADD COLUMN IF NOT EXISTS resolvido_por UUID,
    ADD COLUMN IF NOT EXISTS titulo_resolucao_id UUID
        REFERENCES titulo(id),
    ADD COLUMN IF NOT EXISTS baixa_resolucao_id UUID
        REFERENCES baixa(id);

COMMENT ON COLUMN fila_conciliacao.resolucao IS
    'Ação que resolveu o item na tela de conciliação (Fase 4, tarefa 4.7): vincular ao título certo, baixar parcial mantendo o saldo, virar crédito para o título seguinte, devolver (registro — quem devolve é o vendedor, na conta dele), cancelar a baixa ou confirmar ciência. Nulo enquanto pendente ou revertida automaticamente (G6).';

-- ---------------------------------------------------------
-- credito_contrato — crédito do ponto A6
-- ---------------------------------------------------------
CREATE TABLE IF NOT EXISTS credito_contrato (
    id                      UUID PRIMARY KEY
        DEFAULT uuid_generate_v4(),
    id_cliente              UUID NOT NULL
        REFERENCES cliente(id),
    contrato_id             UUID NOT NULL
        REFERENCES contrato(id),
    fila_conciliacao_id     UUID NOT NULL UNIQUE
        REFERENCES fila_conciliacao(id),
    valor_centavos          BIGINT NOT NULL
        CHECK (valor_centavos > 0),
    valor_aplicado_centavos BIGINT NOT NULL DEFAULT 0
        CHECK (valor_aplicado_centavos >= 0
               AND valor_aplicado_centavos
                   <= valor_centavos),
    estado                  VARCHAR(20) NOT NULL
        DEFAULT 'pendente'
        CHECK (estado IN ('pendente', 'aplicado',
                          'cancelado')),
    id_transacao_provedor   VARCHAR(120),
    titulo_aplicado_id      UUID REFERENCES titulo(id),
    baixa_aplicacao_id      UUID REFERENCES baixa(id),
    criado_por              UUID,
    criado_em               TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    aplicado_em             TIMESTAMPTZ
);

COMMENT ON TABLE credito_contrato IS
    'Crédito registrado na conciliação manual (Fase 4, tarefa 4.7, ponto A6): fica no contrato e abate o próximo título quando ele nascer, com baixa e trilha no título. Não é conta-corrente do cliente final nem saldo livre — excedente continua pendente no mesmo contrato para o título seguinte. Um crédito por item da fila.';

CREATE INDEX IF NOT EXISTS idx_credito_contrato_pendente
    ON credito_contrato(contrato_id, criado_em)
    WHERE estado = 'pendente';

-- Tipos de trilha da resolução e do crédito
-- (spec 4.7), preservando todos os tipos que a V030
-- já aceitava.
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
                           'credito_aplicado'));
