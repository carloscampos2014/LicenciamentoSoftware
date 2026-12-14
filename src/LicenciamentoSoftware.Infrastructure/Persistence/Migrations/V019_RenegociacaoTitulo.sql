-- =========================================================
-- V019 - Módulo financeiro, Fase 2 (tarefa 2.7)
-- Spec: docs/spec-fase-2-regua-inadimplencia.md (decisão E4
-- fechada em 12/12/2026)
--
-- Renegociação: o acordo nasce em título(s) novo(s) ligado(s)
-- ao original por titulo_origem_id (V015), que fica com status
-- 'renegociado' — nunca apagado, nunca baixado. O título do
-- acordo ganha tipo próprio 'renegociacao': reagendar com o
-- tipo do original ('periodo') colidiria com a unicidade de
-- período do contrato, e o número do acordo é sequência dentro
-- do tipo. A cadeia original -> acordo (inclusive novo acordo
-- sobre o acordo) fica visível pelo titulo_origem_id.
--
-- A trigger de saldo da baixa passa a rejeitar também título
-- renegociado: baixa e estorno no original reabririam por trás
-- do acordo um saldo que já fechou nele — quem recebe baixa é
-- o título do acordo. O handler recusa antes, com mensagem
-- limpa; a trigger é a garantia no banco.
--
-- Nenhum título, baixa, licença ou vigência existente muda de
-- valor ou de significado. Idempotente no padrão do projeto,
-- embora o DbUp já ignore scripts aplicados.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP INDEX IF EXISTS idx_titulo_origem;
--   ALTER TABLE titulo DROP CONSTRAINT IF EXISTS titulo_tipo_check;
--   ALTER TABLE titulo
--     ADD CONSTRAINT titulo_tipo_check
--     CHECK (tipo IN ('periodo', 'pro_rata',
--                     'parcela_compra_unica'));
--   (o CHECK antigo só volta se nenhum título 'renegociacao'
--    tiver sido gravado; a função fn_baixa_validar_saldo volta
--    à versão da V016 reaplicando aquele trecho)
-- =========================================================

ALTER TABLE titulo
    DROP CONSTRAINT IF EXISTS titulo_tipo_check;

ALTER TABLE titulo
    ADD CONSTRAINT titulo_tipo_check
    CHECK (tipo IN ('periodo', 'pro_rata',
                    'parcela_compra_unica', 'renegociacao'));

COMMENT ON COLUMN titulo.tipo IS
    'periodo, pro_rata e parcela_compra_unica nascem do contrato; renegociacao é título de acordo ligado ao original renegociado por titulo_origem_id (decisão E4, tarefa 2.7), numerado em sequência dentro do tipo.';

CREATE INDEX IF NOT EXISTS idx_titulo_origem
    ON titulo(titulo_origem_id)
    WHERE titulo_origem_id IS NOT NULL;

-- Saldo de principal (V016, decisão E3) + renegociado não
-- aceita baixa nem estorno (E4): o original nunca é baixado.
-- O teto continua sendo o principal abatido — a parte de
-- juros/multa da baixa não conta para ele.
CREATE OR REPLACE FUNCTION fn_baixa_validar_saldo() RETURNS trigger AS $$
DECLARE
    v_valor_titulo BIGINT;
    v_status_titulo VARCHAR(20);
    v_principal_abatido BIGINT;
    v_total_baixado BIGINT;
    v_principal_novo BIGINT;
BEGIN
    SELECT valor_centavos, status INTO v_valor_titulo, v_status_titulo
    FROM titulo
    WHERE id = NEW.titulo_id
    FOR UPDATE;

    IF NOT FOUND THEN
        RAISE EXCEPTION 'Título % não encontrado para a baixa.', NEW.titulo_id;
    END IF;

    IF v_status_titulo = 'cancelado' THEN
        RAISE EXCEPTION 'Título % está cancelado e não aceita baixa.', NEW.titulo_id;
    END IF;

    IF v_status_titulo = 'renegociado' THEN
        RAISE EXCEPTION 'Título % está renegociado e não aceita baixa nem estorno: baixe o título do acordo.', NEW.titulo_id;
    END IF;

    -- Principal abatido líquido: decomposição com sinal do
    -- tipo; sem decomposição (anterior à Fase 2), o valor
    -- integral já carrega o sinal.
    SELECT COALESCE(SUM(COALESCE(
               CASE WHEN tipo = 'estorno'
                    THEN -valor_principal_centavos
                    ELSE valor_principal_centavos END,
               valor_centavos)), 0),
           COALESCE(SUM(valor_centavos), 0)
      INTO v_principal_abatido, v_total_baixado
    FROM baixa
    WHERE titulo_id = NEW.titulo_id;

    v_principal_novo := COALESCE(
        CASE WHEN NEW.tipo = 'estorno'
             THEN -NEW.valor_principal_centavos
             ELSE NEW.valor_principal_centavos END,
        NEW.valor_centavos);

    IF v_principal_abatido + v_principal_novo > v_valor_titulo THEN
        RAISE EXCEPTION 'Baixa de % centavos excede o saldo do título % (valor %, principal já abatido %).',
            NEW.valor_centavos, NEW.titulo_id, v_valor_titulo,
            v_principal_abatido;
    END IF;

    IF v_principal_abatido + v_principal_novo < 0
       OR v_total_baixado + NEW.valor_centavos < 0 THEN
        RAISE EXCEPTION 'Estorno de % centavos excede o total baixado do título % (já baixado %).',
            NEW.valor_centavos, NEW.titulo_id, v_total_baixado;
    END IF;

    RETURN NEW;
END;
$$ LANGUAGE plpgsql;
