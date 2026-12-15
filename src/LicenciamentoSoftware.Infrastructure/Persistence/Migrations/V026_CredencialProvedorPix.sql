-- =========================================================
-- V026 - Módulo financeiro, Fase 4 (tarefa 4.2)
-- Spec: docs/spec-fase-4-pix-conciliacao.md (issue #297)
-- Decisões G3/G7 fechadas por Carlos em 15/12/2026.
--
-- Credenciais do provedor Pix por vendedor e por
-- ambiente (teste/produção): Access Token e segredo do
-- webhook criptografados em repouso (Data Protection,
-- finalidade própria), nunca exibidos de volta, nunca
-- em log, trilha ou resposta de API — só estado
-- (configurada desde quando, ambiente, conexão
-- testada). O ambiente ativo é um só por vendedor
-- (G7); produção só ativa com credencial de produção
-- cadastrada e conexão testada com sucesso (trava no
-- handler). Sem credencial ativa, a fatura sai sem
-- Pix e a baixa continua manual (critério da issue).
--
-- A trilha de credencial não tem contrato nem título:
-- evento_trilha ganha id_cliente e o CHECK passa a
-- aceitar contrato, título ou vendedor. Tipos novos:
-- credencial cadastrada/substituída/removida/testada
-- e ambiente trocado — sempre sem o valor da
-- credencial (a tabela já dizia isso desde a V012).
--
-- Só a parte da 4.2 da V026 proposta na spec:
-- cobranca_pix é a 4.3, evento_provedor é a 4.4 e a
-- fila de conciliação é a 4.7.
--
-- Aditiva e idempotente no padrão do projeto, embora o
-- DbUp já ignore scripts aplicados. Nenhum contrato,
-- título, fatura ou baixa existente muda; vendedor sem
-- credencial continua exatamente como estava.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TABLE IF EXISTS credencial_provedor;
--   ALTER TABLE cliente
--       DROP COLUMN IF EXISTS ambiente_provedor_pix_ativo,
--       DROP COLUMN IF EXISTS ultimo_webhook_provedor_em;
--   Restaurar o CHECK de evento_trilha sem id_cliente
--   e sem os tipos novos só é possível se ainda não
--   houver evento de credencial gravado; com eventos,
--   eles precisam continuar aceitos — a trilha é
--   imutável e o histórico não se apaga para desfazer
--   a migração. O rollback apaga as credenciais
--   cadastradas (o vendedor recadastra colando de novo).
-- =========================================================

CREATE TABLE IF NOT EXISTS credencial_provedor (
    id                          UUID PRIMARY KEY
        DEFAULT uuid_generate_v4(),
    id_cliente                  UUID NOT NULL
        REFERENCES cliente(id),
    provedor                    VARCHAR(30) NOT NULL
        DEFAULT 'mercado_pago'
        CHECK (provedor IN ('mercado_pago')),
    ambiente                    VARCHAR(10) NOT NULL
        CHECK (ambiente IN ('teste', 'producao')),
    access_token_protegido      TEXT NOT NULL,
    segredo_webhook_protegido   TEXT NOT NULL,
    conexao_testada_em          TIMESTAMPTZ,
    criado_por                  UUID REFERENCES usuario(id),
    criado_em                   TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    atualizado_por              UUID REFERENCES usuario(id),
    atualizado_em               TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    UNIQUE (id_cliente, provedor, ambiente)
);

COMMENT ON TABLE credencial_provedor IS
    'Credencial do provedor Pix do vendedor, por ambiente (Fase 4, tarefa 4.2, decisões G3/G7). Token e segredo criptografados com Data Protection (finalidade própria); o valor nunca é exibido, logado ou devolvido pela API — só estado.';
COMMENT ON COLUMN credencial_provedor.conexao_testada_em IS
    'Último teste de conexão com sucesso nesta credencial. Produção só ativa com este campo preenchido (G7); substituir a credencial zera até o novo teste passar.';

-- Ambiente ativo do vendedor (um só, G7) e último
-- webhook recebido (a tela mostra para o erro de URL
-- no painel do provedor aparecer — ambiguidade A4;
-- quem grava é o endpoint da tarefa 4.4).
ALTER TABLE cliente
    ADD COLUMN IF NOT EXISTS ambiente_provedor_pix_ativo
        VARCHAR(10)
        CHECK (ambiente_provedor_pix_ativo IS NULL
               OR ambiente_provedor_pix_ativo
                   IN ('teste', 'producao')),
    ADD COLUMN IF NOT EXISTS ultimo_webhook_provedor_em
        TIMESTAMPTZ;

COMMENT ON COLUMN cliente.ambiente_provedor_pix_ativo IS
    'Ambiente ativo do provedor Pix do vendedor: teste ou produção, um só (Fase 4, decisão G7). Nulo = nunca configurou; sem credencial do ambiente ativo, a fatura sai sem Pix.';

-- Trilha de credencial é do vendedor, sem contrato
-- nem título.
ALTER TABLE evento_trilha
    ADD COLUMN IF NOT EXISTS id_cliente UUID
        REFERENCES cliente(id);

-- O CHECK da V012 nasceu sem nome explícito: procura
-- pelo texto dele em vez de apostar no nome gerado.
DO $$
DECLARE
    nome TEXT;
BEGIN
    SELECT conname INTO nome
    FROM pg_constraint
    WHERE conrelid = 'evento_trilha'::regclass
      AND contype = 'c'
      AND pg_get_constraintdef(oid) LIKE
          '%contrato_id IS NOT NULL%titulo_id IS NOT NULL%'
      AND pg_get_constraintdef(oid) NOT LIKE
          '%id_cliente%';
    IF nome IS NOT NULL THEN
        EXECUTE format(
            'ALTER TABLE evento_trilha DROP CONSTRAINT %I',
            nome);
    END IF;
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_evento_trilha_dono'
    ) THEN
        ALTER TABLE evento_trilha
            ADD CONSTRAINT ck_evento_trilha_dono
            CHECK (contrato_id IS NOT NULL
                   OR titulo_id IS NOT NULL
                   OR id_cliente IS NOT NULL);
    END IF;
END $$;

CREATE INDEX IF NOT EXISTS idx_evento_trilha_cliente
    ON evento_trilha(id_cliente, criado_em);

-- Tipos de evento da credencial (spec 4.7),
-- preservando todos os tipos que a V025 já aceitava.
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
                           'ambiente_provedor_alterado'));
