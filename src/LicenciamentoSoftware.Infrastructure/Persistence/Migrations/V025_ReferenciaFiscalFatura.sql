-- =========================================================
-- V025 - Módulo financeiro, Fase 3 (tarefa 3.6)
-- Spec: docs/spec-fase-3-cobranca-faturas.md (issue #295)
--
-- Referência do documento fiscal do vendedor na fatura
-- (NF-e/NFS-e/recibo: tipo + número/chave, texto livre
-- validado por tamanho). A fatura é documento de
-- cobrança, não nota fiscal: a emissão fiscal continua
-- no sistema do vendedor, e a plataforma só registra a
-- referência que ele informar — sem referência, o campo
-- fica vazio e nada é inventado.
--
-- É o único campo da fatura que muda depois da emissão,
-- justamente porque o documento fiscal pode nascer
-- depois da cobrança (spec 3.6). A fotografia da
-- emissão continua imutável no banco: o trigger novo
-- só deixa UPDATE que mexe nas colunas da referência
-- (tipo, número, quem e quando atualizou); qualquer
-- outra coluna alterada — ou DELETE — continua
-- recusado, como na V023. Registrar, corrigir e limpar
-- a referência grava trilha 'fatura_referencia_fiscal'
-- com quem/quando e o antes/depois (spec 4.5).
--
-- Aditiva e idempotente no padrão do projeto, embora o
-- DbUp já ignore scripts aplicados. Preserva todos os
-- tipos de evento que a V024 já aceitava; nenhuma
-- fatura, contrato, título ou aviso existente muda —
-- fatura já emitida nasce com a referência vazia.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TRIGGER IF EXISTS trg_fatura_imutavel ON fatura;
--   CREATE TRIGGER trg_fatura_imutavel
--       BEFORE UPDATE OR DELETE ON fatura
--       FOR EACH ROW
--       EXECUTE FUNCTION fn_financeiro_imutavel();
--   DROP FUNCTION IF EXISTS fn_fatura_imutavel();
--   ALTER TABLE fatura
--       DROP COLUMN IF EXISTS referencia_fiscal_tipo,
--       DROP COLUMN IF EXISTS referencia_fiscal_numero,
--       DROP COLUMN IF EXISTS
--           referencia_fiscal_atualizada_por,
--       DROP COLUMN IF EXISTS
--           referencia_fiscal_atualizada_em;
--   Restaurar o CHECK sem o tipo novo (lista da V024)
--   só é possível se ainda não houver evento
--   fatura_referencia_fiscal gravado; com referências
--   já registradas, o tipo precisa continuar aceito —
--   a trilha é imutável e o histórico não se apaga
--   para desfazer a migração. O rollback apaga as
--   referências registradas nas faturas.
-- =========================================================

ALTER TABLE fatura
    ADD COLUMN IF NOT EXISTS referencia_fiscal_tipo
        VARCHAR(30),
    ADD COLUMN IF NOT EXISTS referencia_fiscal_numero
        VARCHAR(100),
    ADD COLUMN IF NOT EXISTS
        referencia_fiscal_atualizada_por UUID
        REFERENCES usuario(id),
    ADD COLUMN IF NOT EXISTS
        referencia_fiscal_atualizada_em TIMESTAMPTZ;

-- Referência é tipo + número juntos, ou vazia: meio
-- preenchida não é referência de documento nenhum.
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_fatura_referencia_fiscal'
    ) THEN
        ALTER TABLE fatura
            ADD CONSTRAINT ck_fatura_referencia_fiscal
            CHECK (
                (referencia_fiscal_tipo IS NULL
                 AND referencia_fiscal_numero IS NULL)
                OR (length(trim(referencia_fiscal_tipo)) > 0
                    AND length(
                        trim(referencia_fiscal_numero)) > 0));
    END IF;
END $$;

COMMENT ON COLUMN fatura.referencia_fiscal_tipo IS
    'Tipo do documento fiscal do vendedor (ex.: NF-e, NFS-e, recibo) registrado na fatura (Fase 3, tarefa 3.6). A fatura é documento de cobrança, não nota fiscal; a emissão fiscal continua no sistema do vendedor.';
COMMENT ON COLUMN fatura.referencia_fiscal_numero IS
    'Número/chave do documento fiscal do vendedor registrado na fatura (Fase 3, tarefa 3.6). Vazio quando o vendedor não informou referência — nada é inventado.';

-- Imutabilidade da fotografia com a única exceção da
-- referência fiscal (spec 3.6): UPDATE só passa se
-- todas as colunas da emissão ficarem idênticas;
-- DELETE nunca passa.
CREATE OR REPLACE FUNCTION fn_fatura_imutavel()
RETURNS trigger AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'Tabela % é imutável: correção é fatura substituta nova, nunca exclusão.', TG_TABLE_NAME;
    END IF;
    IF NEW.id IS DISTINCT FROM OLD.id
       OR NEW.id_cliente IS DISTINCT FROM OLD.id_cliente
       OR NEW.contrato_id IS DISTINCT FROM OLD.contrato_id
       OR NEW.titulo_id IS DISTINCT FROM OLD.titulo_id
       OR NEW.cliente_final_id
           IS DISTINCT FROM OLD.cliente_final_id
       OR NEW.fatura_origem_id
           IS DISTINCT FROM OLD.fatura_origem_id
       OR NEW.sequencia IS DISTINCT FROM OLD.sequencia
       OR NEW.numero IS DISTINCT FROM OLD.numero
       OR NEW.competencia_mes
           IS DISTINCT FROM OLD.competencia_mes
       OR NEW.competencia_ano
           IS DISTINCT FROM OLD.competencia_ano
       OR NEW.emissor_nome IS DISTINCT FROM OLD.emissor_nome
       OR NEW.emissor_documento
           IS DISTINCT FROM OLD.emissor_documento
       OR NEW.emissor_tipo_inscricao
           IS DISTINCT FROM OLD.emissor_tipo_inscricao
       OR NEW.emissor_email IS DISTINCT FROM OLD.emissor_email
       OR NEW.cliente_final_nome
           IS DISTINCT FROM OLD.cliente_final_nome
       OR NEW.cliente_final_documento
           IS DISTINCT FROM OLD.cliente_final_documento
       OR NEW.cliente_final_email
           IS DISTINCT FROM OLD.cliente_final_email
       OR NEW.item_descricao
           IS DISTINCT FROM OLD.item_descricao
       OR NEW.titulo_numero IS DISTINCT FROM OLD.titulo_numero
       OR NEW.titulo_tipo IS DISTINCT FROM OLD.titulo_tipo
       OR NEW.quantidade IS DISTINCT FROM OLD.quantidade
       OR NEW.preco_unitario_centavos
           IS DISTINCT FROM OLD.preco_unitario_centavos
       OR NEW.meses IS DISTINCT FROM OLD.meses
       OR NEW.desconto_percentual
           IS DISTINCT FROM OLD.desconto_percentual
       OR NEW.valor_centavos
           IS DISTINCT FROM OLD.valor_centavos
       OR NEW.periodo_inicio
           IS DISTINCT FROM OLD.periodo_inicio
       OR NEW.periodo_fim IS DISTINCT FROM OLD.periodo_fim
       OR NEW.vencimento IS DISTINCT FROM OLD.vencimento
       OR NEW.multa_percentual
           IS DISTINCT FROM OLD.multa_percentual
       OR NEW.juros_mensal_percentual
           IS DISTINCT FROM OLD.juros_mensal_percentual
       OR NEW.emitido_em IS DISTINCT FROM OLD.emitido_em THEN
        RAISE EXCEPTION 'Fatura é a fotografia imutável da emissão: só a referência fiscal pode mudar depois (tarefa 3.6); correção do resto é fatura substituta nova.';
    END IF;
    RETURN NEW;
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_fatura_imutavel ON fatura;
CREATE TRIGGER trg_fatura_imutavel
    BEFORE UPDATE OR DELETE ON fatura
    FOR EACH ROW EXECUTE FUNCTION fn_fatura_imutavel();

-- Trilha da referência fiscal (spec 4.5), preservando
-- todos os tipos que a V024 já aceitava.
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
                           'fatura_referencia_fiscal'));
