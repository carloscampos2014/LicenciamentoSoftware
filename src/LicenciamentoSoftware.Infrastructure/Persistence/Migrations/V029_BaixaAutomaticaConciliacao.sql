-- =========================================================
-- V029 - Módulo financeiro, Fase 4 (tarefa 4.5)
-- Spec: docs/spec-fase-4-pix-conciliacao.md (issue #300)
-- Decisões G5/G6/G7 fechadas por Carlos em 15/12/2026.
--
-- Baixa automática a partir do webhook: pagamento
-- confirmado pelo provedor baixa o título pelo mesmo
-- caminho da baixa manual, com decomposição
-- juros -> multa -> principal sobre a composição
-- fotografada na cobrança (4.3), forma
-- 'pix_automatico', origem 'automatica' e id da
-- transação do provedor gravado.
--
-- Tolerância G5 (correção de Carlos): diferença de
-- até R$ 1,00 para menos ou para mais baixa e quita
-- igual — a baixa registra o valor realmente
-- recebido, a decomposição fecha a composição
-- fotografada e a diferença absorvida fica em
-- diferenca_tolerancia_centavos (fotografado menos
-- recebido: positiva quando pagou a menos, negativa
-- quando pagou a mais), sem saldo residual nem
-- crédito. Acima de R$ 1,00 não baixa: vai para a
-- fila_conciliacao com o motivo, para a tela da 4.7.
-- O CHECK de magnitude (<= 100) é a trava da G5 no
-- banco: nenhuma baixa absorve mais que R$ 1,00.
--
-- Estorno confirmado (G6, correção de Carlos):
-- reverte a baixa automaticamente com lançamento de
-- estorno espelhando valor, decomposição e
-- diferença da baixa original; vigência e estágio
-- recalculam na leitura. O item fica visível na
-- fila como 'revertida_automaticamente'. A
-- plataforma nunca movimenta dinheiro.
--
-- O índice único (título, id da transação) da V012
-- passa a valer só para tipo 'baixa': o estorno
-- automático carrega o mesmo id de transação do
-- pagamento revertido sem colidir com a baixa
-- original, e a trava contra baixar duas vezes
-- continua a mesma.
--
-- Cobrança ganha o estado 'estornada'; evento do
-- provedor ganha os resultados da conciliação
-- ('baixa_automatica', 'baixa_revertida_automatica',
-- 'duplicado'); trilha ganha baixa automática,
-- divergência e reversão (spec 4.7).
--
-- Aditiva e idempotente no padrão do projeto, embora
-- o DbUp já ignore scripts aplicados. Nenhuma baixa,
-- cobrança ou evento existente muda de valor.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TABLE IF EXISTS fila_conciliacao;
--   ALTER TABLE baixa DROP COLUMN IF EXISTS
--       diferenca_tolerancia_centavos;
--   Restaurar os CHECKs de forma/origem/decomposição
--   da baixa, do estado da cobrança, do resultado do
--   evento e dos tipos de trilha só é possível se
--   ainda não houver baixa automática, cobrança
--   estornada ou evento de conciliação gravados; com
--   eles, precisam continuar aceitos — baixa e
--   trilha são imutáveis e o histórico não se apaga
--   para desfazer a migração. O índice único volta a
--   cobrir estorno apenas se nenhum estorno carregar
--   id de transação repetido da baixa original.
-- =========================================================

-- ---------------------------------------------------------
-- baixa — forma Pix automático, origem automática e
-- diferença de tolerância absorvida (G5)
-- ---------------------------------------------------------
ALTER TABLE baixa
    ADD COLUMN IF NOT EXISTS
        diferenca_tolerancia_centavos BIGINT NOT NULL
        DEFAULT 0
        CHECK (diferenca_tolerancia_centavos
               BETWEEN -100 AND 100);

COMMENT ON COLUMN baixa.diferenca_tolerancia_centavos IS
    'Diferença absorvida na baixa automática (decisão G5): valor fotografado da cobrança menos valor realmente recebido, entre -100 e 100 centavos. Positiva = pagou a menos; negativa = pagou a mais; zero = exato ou baixa manual. A decomposição juros/multa/principal fecha o fotografado; o saldo fecha sem resíduo nem crédito.';

-- Os CHECKs antigos nasceram sem nome explícito
-- (V012/V013/V016): derrubar pelo conteúdo da
-- definição, não pelo nome gerado, para a migração
-- não depender do nome que o PostgreSQL escolheu.
-- Na definição gravada, IN vira
-- "(coluna)::text = ANY ((ARRAY[...])::text[])".
DO $$
DECLARE
    restricao RECORD;
BEGIN
    FOR restricao IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'baixa'::regclass
          AND contype = 'c'
          AND (pg_get_constraintdef(oid)
                   LIKE '%forma_recebimento%ANY%'
               OR pg_get_constraintdef(oid)
                   LIKE '%origem%ANY%')
    LOOP
        EXECUTE format(
            'ALTER TABLE baixa DROP CONSTRAINT %I',
            restricao.conname);
    END LOOP;
END $$;

ALTER TABLE baixa
    ADD CONSTRAINT baixa_forma_recebimento_check
    CHECK (forma_recebimento IS NULL
           OR forma_recebimento IN
               ('pix_manual', 'pix_automatico',
                'transferencia', 'boleto', 'cartao',
                'dinheiro', 'outro'));

ALTER TABLE baixa
    ADD CONSTRAINT baixa_origem_check
    CHECK (origem IN ('webhook', 'manual', 'teste',
                      'automatica'));

-- Decomposição fecha com o valor do lançamento mais
-- a diferença absorvida (G5): sem tolerância, é a
-- mesma conta da V016; com tolerância, juros + multa
-- + principal fecha a composição fotografada e o
-- valor_centavos continua sendo o recebido de fato.
ALTER TABLE baixa
    DROP CONSTRAINT IF EXISTS baixa_decomposicao_fecha;

ALTER TABLE baixa
    ADD CONSTRAINT baixa_decomposicao_fecha
    CHECK (
        (valor_juros_centavos IS NULL
         AND valor_multa_centavos IS NULL
         AND valor_principal_centavos IS NULL
         AND diferenca_tolerancia_centavos = 0)
        OR (valor_juros_centavos IS NOT NULL
            AND valor_multa_centavos IS NOT NULL
            AND valor_principal_centavos IS NOT NULL
            AND valor_juros_centavos
                + valor_multa_centavos
                + valor_principal_centavos
                = ABS(valor_centavos)
                  + diferenca_tolerancia_centavos)
    );

COMMENT ON CONSTRAINT baixa_decomposicao_fecha ON baixa IS
    'Decomposição do abatimento (decisões E3/G5): ou não há decomposição (baixa anterior à Fase 2, diferença zero), ou juros+multa+principal fecha com o valor do lançamento mais a diferença de tolerância absorvida. Componentes são magnitude (>= 0); o sinal vem do tipo (estorno desfaz a decomposição original).';

-- Idempotência da baixa automática: a mesma
-- transação do provedor não baixa duas vezes. O
-- estorno automático carrega o mesmo id e fica fora
-- do índice — quem barra estorno duplicado é a
-- conciliação conferir o estorno já gravado.
DROP INDEX IF EXISTS uq_baixa_transacao_provedor;
CREATE UNIQUE INDEX IF NOT EXISTS
    uq_baixa_transacao_provedor
    ON baixa(titulo_id, id_transacao_provedor)
    WHERE id_transacao_provedor IS NOT NULL
      AND tipo = 'baixa';

-- ---------------------------------------------------------
-- cobranca_pix — estado estornada (G6)
-- ---------------------------------------------------------
DO $$
DECLARE
    restricao RECORD;
BEGIN
    FOR restricao IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'cobranca_pix'::regclass
          AND contype = 'c'
          AND pg_get_constraintdef(oid)
              LIKE '%estado%ANY%'
    LOOP
        EXECUTE format(
            'ALTER TABLE cobranca_pix '
            || 'DROP CONSTRAINT %I',
            restricao.conname);
    END LOOP;
END $$;

ALTER TABLE cobranca_pix
    ADD CONSTRAINT cobranca_pix_estado_check
    CHECK (estado IN ('pendente', 'paga', 'expirada',
                      'cancelada', 'divergente',
                      'estornada'));

-- ---------------------------------------------------------
-- evento_provedor — resultados da conciliação (4.5)
-- ---------------------------------------------------------
DO $$
DECLARE
    restricao RECORD;
BEGIN
    FOR restricao IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'evento_provedor'::regclass
          AND contype = 'c'
          AND pg_get_constraintdef(oid)
              LIKE '%resultado%ANY%'
    LOOP
        EXECUTE format(
            'ALTER TABLE evento_provedor '
            || 'DROP CONSTRAINT %I',
            restricao.conname);
    END LOOP;
END $$;

ALTER TABLE evento_provedor
    ADD CONSTRAINT evento_provedor_resultado_check
    CHECK (resultado IN ('paga_aguardando_baixa',
                         'baixa_automatica',
                         'baixa_revertida_automatica',
                         'duplicado',
                         'sem_pagamento',
                         'expirada',
                         'cancelada',
                         'estorno_registrado',
                         'estado_desconhecido',
                         'aguardando_conciliacao',
                         'consulta_falhou',
                         'rejeitado'));

-- ---------------------------------------------------------
-- fila_conciliacao — divergências e estornos para o
-- vendedor ver e resolver (tela e ações são a 4.7;
-- aqui só o registro com motivo, G5/G6). Dinheiro
-- recebido sempre aparece em algum lugar: divergência
-- acima da tolerância, pagamento duplicado, título
-- cancelado/renegociado/já baixado, ambiente trocado,
-- módulo desligado e o estorno já revertido.
-- ---------------------------------------------------------
CREATE TABLE IF NOT EXISTS fila_conciliacao (
    id                      UUID PRIMARY KEY
        DEFAULT uuid_generate_v4(),
    id_cliente              UUID NOT NULL
        REFERENCES cliente(id),
    cobranca_pix_id         UUID NOT NULL
        REFERENCES cobranca_pix(id),
    contrato_id             UUID NOT NULL
        REFERENCES contrato(id),
    titulo_id               UUID NOT NULL
        REFERENCES titulo(id),
    evento_provedor_id      UUID
        REFERENCES evento_provedor(id),
    provedor                VARCHAR(30) NOT NULL
        DEFAULT 'mercado_pago'
        CHECK (provedor IN ('mercado_pago')),
    ambiente                VARCHAR(10) NOT NULL
        CHECK (ambiente IN ('teste', 'producao')),
    motivo                  VARCHAR(60) NOT NULL
        CHECK (motivo IN (
            'valor_divergente',
            'valor_pago_ausente',
            'pagamento_duplicado',
            'paga_apos_encerramento',
            'titulo_ja_baixado',
            'titulo_cancelado',
            'titulo_renegociado',
            'contrato_cancelado',
            'ambiente_divergente',
            'modulo_financeiro_desligado',
            'saldo_divergente',
            'estorno_confirmado',
            'estorno_sem_baixa_automatica')),
    -- 'pendente' espera a ação do vendedor (4.7);
    -- 'revertida_automaticamente' é o estorno da G6,
    -- já resolvido pela plataforma, só para ele ver.
    estado                  VARCHAR(40) NOT NULL
        DEFAULT 'pendente'
        CHECK (estado IN ('pendente',
                          'revertida_automaticamente',
                          'resolvida')),
    valor_esperado_centavos BIGINT
        CHECK (valor_esperado_centavos IS NULL
               OR valor_esperado_centavos >= 0),
    valor_pago_centavos     BIGINT
        CHECK (valor_pago_centavos IS NULL
               OR valor_pago_centavos >= 0),
    id_transacao_provedor   VARCHAR(120),
    baixa_id                UUID REFERENCES baixa(id),
    criado_em               TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    resolvido_em            TIMESTAMPTZ
);

COMMENT ON TABLE fila_conciliacao IS
    'Fila de conciliação manual do Pix (Fase 4, tarefa 4.5, decisões G5/G6): divergência acima da tolerância de R$ 1,00, duplicado, título encerrado, ambiente trocado e estorno já revertido automaticamente, com motivo e valores. Tela e ações de resolução são a tarefa 4.7; dinheiro recebido nunca some sem registro.';

-- O mesmo fato não entra duas vezes na fila:
-- webhook repetido com evento novo sobre a mesma
-- cobrança, motivo e transação é um item só.
CREATE UNIQUE INDEX IF NOT EXISTS
    uq_fila_conciliacao_fato
    ON fila_conciliacao(
        cobranca_pix_id, motivo,
        COALESCE(id_transacao_provedor, ''));

CREATE INDEX IF NOT EXISTS idx_fila_conciliacao_vendedor
    ON fila_conciliacao(id_cliente, estado, criado_em);
CREATE INDEX IF NOT EXISTS idx_fila_conciliacao_titulo
    ON fila_conciliacao(titulo_id, criado_em);

-- Tipos de evento da conciliação (spec 4.7),
-- preservando todos os tipos que a V028 já aceitava.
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
                           'baixa_revertida_automatica'));
