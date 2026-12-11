-- =========================================================
-- V013 - Módulo financeiro, Fase 1 (tarefas 1.1/1.2)
-- Spec: docs/spec-fase-1-nucleo-financeiro.md (seção 4.2)
--
-- Migração ADITIVA sobre a V012: só acrescenta colunas
-- anuláveis/com padrão e índices que os requisitos da Fase 1
-- pedem e o modelo 0.6 não listou nominalmente:
--   contrato: tipo de contagem, preço unitário, desconto,
--     data de início, número de parcelas, escolhas do vendedor
--     (0.2, 0.3, 0.4 e D2) e cliente_final_id herdado da
--     licença vinculada (D1);
--   titulo: período de referência e componentes fotografados
--     do valor (geração é a tarefa 1.3);
--   baixa: forma de recebimento (tarefa 1.4 / decisão D5);
--   evento_trilha: ator identificado e tipos de evento da
--     seção 4.7 da spec da Fase 1.
--
-- Decisão D1 (Carlos, 11/12/2026): contrato só nasce sobre
-- licença existente ainda não vinculada a nenhum contrato, e
-- é UM contrato por licença PARA SEMPRE. O índice único sobre
-- contrato.licenca_id garante isso no banco (licença com
-- contrato cancelado/encerrado não aceita contrato novo).
-- licenca_id continua anulável na coluna (compatibilidade com
-- a V012); o fluxo da Fase 1 sempre grava o vínculo.
--
-- Nenhuma licença existente é alterada e nenhum dado existente
-- muda de significado. Idempotente no padrão do projeto
-- (IF NOT EXISTS), embora o DbUp já ignore scripts aplicados.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP INDEX IF EXISTS uq_contrato_licenca;
--   DROP INDEX IF EXISTS uq_titulo_contrato_periodo;
--   ALTER TABLE contrato
--     DROP COLUMN IF EXISTS tipo_contagem,
--     DROP COLUMN IF EXISTS preco_unitario_centavos,
--     DROP COLUMN IF EXISTS desconto_percentual,
--     DROP COLUMN IF EXISTS data_inicio,
--     DROP COLUMN IF EXISTS numero_parcelas,
--     DROP COLUMN IF EXISTS gerar_primeiro_titulo_automatico,
--     DROP COLUMN IF EXISTS politica_pos_quitacao,
--     DROP COLUMN IF EXISTS regra_ampliacao,
--     DROP COLUMN IF EXISTS regra_transferencia,
--     DROP COLUMN IF EXISTS politica_devolucao,
--     DROP COLUMN IF EXISTS cliente_final_id;
--   ALTER TABLE titulo
--     DROP COLUMN IF EXISTS periodo_inicio,
--     DROP COLUMN IF EXISTS periodo_fim,
--     DROP COLUMN IF EXISTS quantidade_fotografada,
--     DROP COLUMN IF EXISTS preco_unitario_centavos,
--     DROP COLUMN IF EXISTS meses_fotografados,
--     DROP COLUMN IF EXISTS desconto_percentual;
--   ALTER TABLE baixa DROP COLUMN IF EXISTS forma_recebimento;
--   ALTER TABLE evento_trilha DROP COLUMN IF EXISTS ator_usuario_id;
--   (o CHECK de tipo_evento volta ao conjunto da V012 apenas
--    se nenhum evento novo tiver sido gravado)
-- =========================================================

-- ---------------------------------------------------------
-- contrato — campos da Fase 1 (1.1/1.2) e escolhas do vendedor
-- ---------------------------------------------------------
ALTER TABLE contrato
    ADD COLUMN IF NOT EXISTS cliente_final_id UUID REFERENCES cliente_final(id),
    ADD COLUMN IF NOT EXISTS tipo_contagem VARCHAR(20)
        CHECK (tipo_contagem IN ('usuario', 'instalacao')),
    ADD COLUMN IF NOT EXISTS preco_unitario_centavos BIGINT
        CHECK (preco_unitario_centavos >= 0),
    ADD COLUMN IF NOT EXISTS desconto_percentual NUMERIC(5,2) NOT NULL DEFAULT 0
        CHECK (desconto_percentual >= 0 AND desconto_percentual <= 100),
    ADD COLUMN IF NOT EXISTS data_inicio DATE,
    ADD COLUMN IF NOT EXISTS numero_parcelas INTEGER
        CHECK (numero_parcelas IS NULL OR numero_parcelas >= 1),
    -- Escolha D2 do vendedor no cadastro (sugestão pré-selecionada:
    -- primeiro título automático ao salvar). A geração do título
    -- em si é a tarefa 1.3; aqui a escolha fica gravada.
    ADD COLUMN IF NOT EXISTS gerar_primeiro_titulo_automatico BOOLEAN NOT NULL DEFAULT TRUE,
    -- Escolhas 0.2/0.3/0.4 do vendedor, gravadas no contrato.
    -- Sugestões pré-selecionadas: 0.2-A, 0.3 A2+B1, 0.4-B.
    ADD COLUMN IF NOT EXISTS politica_pos_quitacao VARCHAR(30)
        CHECK (politica_pos_quitacao IN ('fim_vigencia_anterior', 'data_baixa', 'hibrida')),
    ADD COLUMN IF NOT EXISTS regra_ampliacao VARCHAR(20)
        CHECK (regra_ampliacao IN ('proximo_titulo', 'pro_rata')),
    ADD COLUMN IF NOT EXISTS regra_transferencia VARCHAR(30)
        CHECK (regra_transferencia IN ('transferencia_gratuita', 'nova_compra')),
    ADD COLUMN IF NOT EXISTS politica_devolucao VARCHAR(30)
        CHECK (politica_devolucao IN ('proporcional', 'sem_devolucao'));

COMMENT ON COLUMN contrato.preco_unitario_centavos IS
    'Preço unitário MENSAL por assento/instalação, em centavos (decisão D4). Valor do período = quantidade x unitário mensal x meses da periodicidade x (1 - desconto), calculado no servidor com um único arredondamento. Na compra única, é o unitário da compra.';
COMMENT ON COLUMN contrato.cliente_final_id IS
    'Cliente final herdado da licença vinculada (decisão D1). cliente_nome/cliente_documento/cliente_contato guardam a fotografia no momento do cadastro.';

-- D1: um contrato por licença, para sempre.
CREATE UNIQUE INDEX IF NOT EXISTS uq_contrato_licenca
    ON contrato(licenca_id)
    WHERE licenca_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS idx_contrato_cliente_final
    ON contrato(id_cliente, cliente_final_id);

-- ---------------------------------------------------------
-- titulo — período de referência e fotografia do valor (1.3)
-- ---------------------------------------------------------
ALTER TABLE titulo
    ADD COLUMN IF NOT EXISTS periodo_inicio DATE,
    ADD COLUMN IF NOT EXISTS periodo_fim DATE,
    ADD COLUMN IF NOT EXISTS quantidade_fotografada INTEGER,
    ADD COLUMN IF NOT EXISTS preco_unitario_centavos BIGINT,
    ADD COLUMN IF NOT EXISTS meses_fotografados INTEGER,
    ADD COLUMN IF NOT EXISTS desconto_percentual NUMERIC(5,2);

COMMENT ON COLUMN titulo.periodo_inicio IS
    'Início do período de referência do título (tarefa 1.3). Componentes fotografados: mudar preço/desconto do contrato depois não altera título já gerado.';

-- D3: um título de período por (contrato, período) — gerar duas
-- vezes não duplica.
CREATE UNIQUE INDEX IF NOT EXISTS uq_titulo_contrato_periodo
    ON titulo(contrato_id, periodo_inicio)
    WHERE tipo = 'periodo' AND periodo_inicio IS NOT NULL;

-- ---------------------------------------------------------
-- baixa — forma de recebimento (1.4 / decisão D5)
-- ---------------------------------------------------------
ALTER TABLE baixa
    ADD COLUMN IF NOT EXISTS forma_recebimento VARCHAR(20)
        CHECK (forma_recebimento IN ('pix_manual', 'transferencia', 'boleto',
                                      'cartao', 'dinheiro', 'outro'));

-- ---------------------------------------------------------
-- evento_trilha — ator identificado e tipos da Fase 1 (4.7)
-- ---------------------------------------------------------
ALTER TABLE evento_trilha
    ADD COLUMN IF NOT EXISTS ator_usuario_id UUID REFERENCES usuario(id);

ALTER TABLE evento_trilha
    DROP CONSTRAINT IF EXISTS evento_trilha_tipo_evento_check;

ALTER TABLE evento_trilha
    ADD CONSTRAINT evento_trilha_tipo_evento_check
    CHECK (tipo_evento IN ('criacao', 'edicao', 'encerramento',
                           'vinculo_licenca', 'cobranca_emitida',
                           'titulo_gerado', 'baixa', 'quitacao', 'estorno',
                           'mudanca_status_licenca', 'vigencia',
                           'ampliacao', 'reducao', 'transferencia',
                           'cancelamento', 'regra_alterada'));
