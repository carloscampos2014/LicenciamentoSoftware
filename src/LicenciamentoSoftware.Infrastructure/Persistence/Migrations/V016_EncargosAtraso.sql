-- =========================================================
-- V016 - Módulo financeiro, Fase 2 (tarefa 2.2)
-- Spec: docs/spec-fase-2-regua-inadimplencia.md (seção 4.3,
-- decisão E3 fechada em 12/12/2026)
--
-- Encargos do atraso: multa e juros são calculados na leitura
-- sobre o saldo de principal (nenhuma coluna nova de encargo
-- em título aberto), e a baixa grava a decomposição do que
-- abateu (juros/multa/principal, colunas da V015). Para a
-- quitação com encargos caber no banco, o saldo que as
-- triggers da V012 protegem passa a ser o saldo de PRINCIPAL:
--
--   * principal abatido de um lançamento = valor_principal
--     da decomposição, com sinal do tipo (estorno desfaz);
--     lançamento anterior à Fase 2, sem decomposição, conta
--     pelo valor integral — é o que ele abateu de fato.
--   * baixa não pode abater principal acima do valor do
--     título; a parte de juros/multa não conta para esse
--     teto (o teto do total devido, com encargos recalculados
--     no dia, é validado na aplicação — o banco não recalcula
--     encargo). Estorno não pode devolver principal acima do
--     principal já abatido, nem valor acima do total baixado.
--   * status 'baixado' quando o principal abatido cobre o
--     valor do título; estorno que reabre principal volta
--     para 'aberto'.
--   * decomposição gravada fecha com o valor do lançamento:
--     juros + multa + principal = |valor| (CHECK novo).
--
-- Nenhum dado existente muda de valor ou de significado:
-- baixa antiga sem decomposição continua contando integral
-- como principal, como contava antes.
--
-- Rollback documentado (manual, apenas se necessário):
--   restaurar fn_baixa_validar_saldo() e
--   fn_baixa_atualizar_status_titulo() da V012 e derrubar o
--   CHECK baixa_decomposicao_fecha. Só é seguro se nenhuma
--   baixa com encargos tiver sido gravada — com decomposição
--   no banco, as triggers antigas rejeitariam o estado atual.
-- =========================================================

-- ---------------------------------------------------------
-- Decomposição fecha com o valor do lançamento (E3)
-- ---------------------------------------------------------
ALTER TABLE baixa
    DROP CONSTRAINT IF EXISTS baixa_decomposicao_fecha;

ALTER TABLE baixa
    ADD CONSTRAINT baixa_decomposicao_fecha
    CHECK (
        (valor_juros_centavos IS NULL
         AND valor_multa_centavos IS NULL
         AND valor_principal_centavos IS NULL)
        OR (valor_juros_centavos IS NOT NULL
            AND valor_multa_centavos IS NOT NULL
            AND valor_principal_centavos IS NOT NULL
            AND valor_juros_centavos + valor_multa_centavos
                + valor_principal_centavos = ABS(valor_centavos))
    );

COMMENT ON CONSTRAINT baixa_decomposicao_fecha ON baixa IS
    'Decomposição do abatimento (decisão E3): ou não há decomposição (baixa anterior à Fase 2), ou juros+multa+principal fecha com o valor do lançamento. Componentes são magnitude (>= 0); o sinal vem do tipo (estorno desfaz a decomposição original).';

-- ---------------------------------------------------------
-- Saldo de principal: teto da baixa e do estorno
-- ---------------------------------------------------------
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

-- ---------------------------------------------------------
-- Status acompanha o principal: 'baixado' quando o principal
-- abatido cobre o valor; estorno que reabre volta 'aberto'.
-- ---------------------------------------------------------
CREATE OR REPLACE FUNCTION fn_baixa_atualizar_status_titulo() RETURNS trigger AS $$
DECLARE
    v_valor_titulo BIGINT;
    v_principal_abatido BIGINT;
BEGIN
    SELECT valor_centavos INTO v_valor_titulo
    FROM titulo WHERE id = NEW.titulo_id;

    SELECT COALESCE(SUM(COALESCE(
               CASE WHEN tipo = 'estorno'
                    THEN -valor_principal_centavos
                    ELSE valor_principal_centavos END,
               valor_centavos)), 0)
      INTO v_principal_abatido
    FROM baixa WHERE titulo_id = NEW.titulo_id;

    IF v_principal_abatido >= v_valor_titulo THEN
        UPDATE titulo SET status = 'baixado'
        WHERE id = NEW.titulo_id AND status IN ('aberto', 'vencido');
    ELSE
        UPDATE titulo SET status = 'aberto'
        WHERE id = NEW.titulo_id AND status = 'baixado';
    END IF;

    RETURN NEW;
END;
$$ LANGUAGE plpgsql;
