-- =========================================================
-- V027 - Módulo financeiro, Fase 4 (tarefa 4.3)
-- Spec: docs/spec-fase-4-pix-conciliacao.md (issue #298)
-- Decisões G1/G2/G7 fechadas por Carlos em 15/12/2026.
--
-- Cobrança Pix da fatura: nasce junto com a fatura
-- como passo separado e repetível (G2) — falha do
-- provedor nunca bloqueia título, fatura ou aviso; a
-- linha nasce 'pendente' antes da chamada, guarda a
-- última falha e o job tenta de novo enquanto o
-- título não venceu. Sem credencial ativa, nenhuma
-- linha é criada e a fatura sai sem Pix (G2).
--
-- Validade só até o fim do dia do vencimento, em
-- America/Sao_Paulo (G1, correção de Carlos): vencido
-- o título, o Pix expira, sem reemissão — o acerto
-- com multa/juros é manual, ou nasce título
-- substituto de renegociação com Pix novo. Cobrança
-- de título pago, cancelado ou renegociado é
-- cancelada e nunca aparece como pagável em PDF novo.
--
-- Uma cobrança por título (e por fatura), referência
-- própria única — é ela que viaja como
-- external_reference e chave de idempotência ao
-- provedor, para repetir a criação sem duplicar.
-- Valor e composição (principal/multa/juros) são
-- fotografados na criação, para a conferência da
-- baixa (4.5) e da fila (4.7). Ambiente gravado na
-- linha (G7): cobrança de teste nunca se mistura com
-- produção. Nenhuma credencial mora nesta tabela.
--
-- Só a parte da 4.3 da V026 proposta na spec:
-- evento_provedor é a 4.4 e a fila de conciliação é
-- a 4.7. Estados 'paga' e 'divergente' já nascem no
-- CHECK porque a spec os define para a tabela; quem
-- os grava é a conciliação (4.5/4.7), não esta tarefa.
--
-- Aditiva e idempotente no padrão do projeto, embora
-- o DbUp já ignore scripts aplicados. Nenhum
-- contrato, título, fatura ou baixa existente muda.
--
-- Rollback documentado (manual, apenas se necessário):
--   DROP TABLE IF EXISTS cobranca_pix;
--   Restaurar o CHECK de evento_trilha sem os tipos
--   cobranca_pix_* só é possível se ainda não houver
--   evento de cobrança gravado; com eventos, eles
--   precisam continuar aceitos — a trilha é imutável
--   e o histórico não se apaga para desfazer a
--   migração. O rollback apaga as cobranças criadas;
--   cobrança já criada no provedor continua existindo
--   lá até expirar no vencimento (G1).
-- =========================================================

CREATE TABLE IF NOT EXISTS cobranca_pix (
    id                          UUID PRIMARY KEY
        DEFAULT uuid_generate_v4(),
    id_cliente                  UUID NOT NULL
        REFERENCES cliente(id),
    contrato_id                 UUID NOT NULL
        REFERENCES contrato(id),
    titulo_id                   UUID NOT NULL
        REFERENCES titulo(id),
    fatura_id                   UUID NOT NULL
        REFERENCES fatura(id),
    provedor                    VARCHAR(30) NOT NULL
        DEFAULT 'mercado_pago'
        CHECK (provedor IN ('mercado_pago')),
    ambiente                    VARCHAR(10) NOT NULL
        CHECK (ambiente IN ('teste', 'producao')),
    -- Referência própria da plataforma: liga provedor,
    -- título e fatura sem depender de texto livre. É o
    -- external_reference e a chave de idempotência da
    -- chamada; o txid próprio é o mesmo identificador
    -- (a API de Orders não recebe txid separado).
    referencia                  VARCHAR(64) NOT NULL,
    txid                        VARCHAR(64) NOT NULL,
    id_provedor                 VARCHAR(120),
    -- Valor e composição fotografados na criação (spec
    -- 4.3): o que o QR cobra, decomposto em principal,
    -- multa e juros abertos naquele momento.
    valor_centavos              BIGINT NOT NULL
        CHECK (valor_centavos > 0),
    valor_principal_centavos    BIGINT NOT NULL
        CHECK (valor_principal_centavos >= 0),
    valor_multa_centavos        BIGINT NOT NULL
        CHECK (valor_multa_centavos >= 0),
    valor_juros_centavos        BIGINT NOT NULL
        CHECK (valor_juros_centavos >= 0),
    -- String EMV do QR/copia-e-cola devolvida pelo
    -- provedor; nula enquanto a criação não concluiu
    -- (pendente de nova tentativa, G2).
    copia_e_cola                TEXT,
    validade_ate                TIMESTAMPTZ NOT NULL,
    estado                      VARCHAR(20) NOT NULL
        DEFAULT 'pendente'
        CHECK (estado IN ('pendente', 'paga', 'expirada',
                          'cancelada', 'divergente')),
    status_provedor             VARCHAR(60),
    detalhe_status_provedor     VARCHAR(200),
    -- Última falha de criação/cancelamento, visível na
    -- tela da fatura (G2): tipo traduzido e mensagem
    -- sem credencial nem corpo cru do provedor.
    tentativas                  INTEGER NOT NULL DEFAULT 0
        CHECK (tentativas >= 0),
    ultima_tentativa_em         TIMESTAMPTZ,
    ultimo_erro_tipo            VARCHAR(40),
    ultimo_erro_mensagem        VARCHAR(500),
    criado_em                   TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    atualizado_em               TIMESTAMPTZ NOT NULL
        DEFAULT now(),
    encerrada_em                TIMESTAMPTZ,
    -- Uma cobrança por título e por fatura, sem
    -- reemissão (G1); referência única no provedor.
    CONSTRAINT uq_cobranca_pix_titulo UNIQUE (titulo_id),
    CONSTRAINT uq_cobranca_pix_fatura UNIQUE (fatura_id),
    CONSTRAINT uq_cobranca_pix_referencia UNIQUE (referencia),
    CHECK (valor_centavos = valor_principal_centavos
           + valor_multa_centavos
           + valor_juros_centavos)
);

COMMENT ON TABLE cobranca_pix IS
    'Cobrança Pix da fatura na conta do vendedor (Fase 4, tarefa 4.3, decisões G1/G2/G7): uma por título, válida só até o vencimento, sem reemissão; valor/composição fotografados, copia-e-cola do provedor e ambiente gravado. O dinheiro cai direto na conta do vendedor; a plataforma nunca guarda dinheiro nem dado de cartão.';
COMMENT ON COLUMN cobranca_pix.copia_e_cola IS
    'String EMV do QR Code/copia-e-cola devolvida pelo provedor. Nula enquanto a criação está pendente de nova tentativa (G2); PDF de título vencido/pago/cancelado nunca a exibe como pagável (G1).';

CREATE INDEX IF NOT EXISTS idx_cobranca_pix_vendedor
    ON cobranca_pix(id_cliente, estado, validade_ate);
CREATE INDEX IF NOT EXISTS idx_cobranca_pix_contrato
    ON cobranca_pix(contrato_id);
CREATE INDEX IF NOT EXISTS idx_cobranca_pix_provedor
    ON cobranca_pix(provedor, id_provedor)
    WHERE id_provedor IS NOT NULL;

-- Tipos de evento da cobrança (spec 4.7),
-- preservando todos os tipos que a V026 já aceitava.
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
                           'cobranca_pix_falha'));
