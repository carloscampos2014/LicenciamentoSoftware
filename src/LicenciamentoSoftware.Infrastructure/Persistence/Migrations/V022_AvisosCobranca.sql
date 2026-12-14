-- =========================================================
-- V022 - Módulo financeiro, Fase 3 (tarefa 3.3)
-- Spec: docs/spec-fase-3-cobranca-faturas.md (decisões
-- F1/F3/F7 fechadas em 14/12/2026, issue #292)
--
-- Avisos automáticos de cobrança nos marcos fixos do job
-- da plataforma (5 dias antes do vencimento, no
-- vencimento, vencido, tolerância/aviso prévio do
-- restrito e antes da suspensão), sem interruptor do
-- vendedor (F1). Cada tentativa fica registrada com
-- data, canal, destinatário, marco e resultado
-- (enviado/falhou com motivo/suprimido por opt-out) —
-- na tabela aviso_cobranca e na trilha existente
-- (spec 4.5). Falha de e-mail não adia o efeito do
-- estágio (F7); só o adiamento da E7 adia.
--
-- O que esta migração faz, e só isto:
--   1) tabela aviso_cobranca, imutável como a trilha,
--      com unicidade (título, marco, canal): o mesmo
--      aviso nunca sai duas vezes para o mesmo título,
--      mesmo com job repetido ou atrasado;
--   2) cliente_final ganha o e-mail de cobrança
--      corrigível pelo vendedor (nulo = usa o e-mail
--      cadastrado) e o opt-out de avisos automáticos
--      (LGPD/F3), com a data em que foi registrado;
--   3) evento_trilha aceita 'aviso_cobranca' e
--      'cliente_final_avisos', preservando todos os
--      tipos que a V021 já aceitava.
--
-- Nenhum contrato, título, baixa, licença ou vigência
-- existente muda de valor ou de significado. Aditiva e
-- idempotente no padrão do projeto, embora o DbUp já
-- ignore scripts aplicados. Sem link público e sem
-- endpoint público novo (F4); a fatura em PDF anexada
-- é a tarefa 3.4 — aqui o aviso sai sem anexo.
--
-- Rollback documentado (manual, apenas se necessário):
--   -- Desligar antes o job recorrente no Hangfire.
--   DROP TABLE IF EXISTS aviso_cobranca;
--   ALTER TABLE cliente_final
--       DROP COLUMN IF EXISTS email_cobranca,
--       DROP COLUMN IF EXISTS avisos_cobranca_opt_out,
--       DROP COLUMN IF EXISTS avisos_cobranca_opt_out_em;
--   -- Restaurar o CHECK sem os tipos novos (lista da
--   -- V021) só é possível se ainda não houver evento
--   -- desses tipos gravado; com avisos já registrados,
--   -- os tipos precisam continuar aceitos — a trilha é
--   -- imutável e o histórico não se apaga para desfazer
--   -- a migração.
-- =========================================================

CREATE TABLE IF NOT EXISTS aviso_cobranca (
    id               UUID PRIMARY KEY DEFAULT uuid_generate_v4(),
    id_cliente       UUID NOT NULL REFERENCES cliente(id),
    contrato_id      UUID NOT NULL REFERENCES contrato(id),
    titulo_id        UUID NOT NULL REFERENCES titulo(id),
    cliente_final_id UUID REFERENCES cliente_final(id),
    marco            VARCHAR(30) NOT NULL
        CHECK (marco IN ('antes_vencimento', 'vencimento',
                         'vencido', 'tolerancia',
                         'antes_suspensao')),
    canal            VARCHAR(20) NOT NULL DEFAULT 'email'
        CHECK (canal IN ('email')),
    destinatario     VARCHAR(300) NOT NULL,
    resultado        VARCHAR(20) NOT NULL
        CHECK (resultado IN ('enviado', 'falhou', 'suprimido')),
    motivo           TEXT,
    valor_centavos   BIGINT NOT NULL
        CHECK (valor_centavos >= 0),
    vencimento       DATE NOT NULL,
    data_marco       DATE NOT NULL,
    data_referencia  DATE NOT NULL,
    proximo_estagio  INTEGER
        CHECK (proximo_estagio IS NULL
               OR proximo_estagio BETWEEN 0 AND 5),
    proximo_marco_em DATE,
    criado_em        TIMESTAMPTZ NOT NULL DEFAULT now(),
    -- Idempotência por (título, marco, canal) — spec 4.3:
    -- job repetido, atrasado ou concorrente não duplica
    -- aviso, nem reenvia em loop o que falhou (F3/F7).
    CONSTRAINT uq_aviso_cobranca_titulo_marco_canal
        UNIQUE (titulo_id, marco, canal)
);

COMMENT ON TABLE aviso_cobranca IS
    'Tentativas de aviso automático de cobrança (Fase 3, tarefa 3.3): marco, canal, destinatário, resultado/motivo e valor fotografado no envio. Imutável; unicidade (título, marco, canal) é a idempotência do job.';

CREATE INDEX IF NOT EXISTS idx_aviso_cobranca_contrato
    ON aviso_cobranca(contrato_id, criado_em);
CREATE INDEX IF NOT EXISTS idx_aviso_cobranca_vendedor
    ON aviso_cobranca(id_cliente, resultado, criado_em);

-- Imutabilidade no mesmo padrão de baixa/evento_trilha
-- (função da V012): correção é registro novo, nunca edição.
DROP TRIGGER IF EXISTS trg_aviso_cobranca_imutavel
    ON aviso_cobranca;
CREATE TRIGGER trg_aviso_cobranca_imutavel
    BEFORE UPDATE OR DELETE ON aviso_cobranca
    FOR EACH ROW EXECUTE FUNCTION fn_financeiro_imutavel();

-- E-mail de cobrança corrigível e opt-out por cliente
-- final (decisão F3/LGPD): opt-out suprime o aviso
-- automático com registro da supressão, nunca em
-- silêncio; não impede o vendedor de cobrar pelos
-- canais dele.
ALTER TABLE cliente_final
    ADD COLUMN IF NOT EXISTS email_cobranca VARCHAR(300),
    ADD COLUMN IF NOT EXISTS avisos_cobranca_opt_out
        BOOLEAN NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS avisos_cobranca_opt_out_em
        TIMESTAMPTZ;

COMMENT ON COLUMN cliente_final.email_cobranca IS
    'E-mail de cobrança corrigido pelo vendedor (Fase 3, tarefa 3.3); nulo = usa cliente_final.email.';
COMMENT ON COLUMN cliente_final.avisos_cobranca_opt_out IS
    'Opt-out de avisos automáticos de cobrança (F3): TRUE suprime o envio automático, com supressão registrada.';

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
                           'cliente_final_avisos'));
