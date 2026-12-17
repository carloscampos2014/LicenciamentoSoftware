using System.Data;
using System.Globalization;
using System.Text.Json;
using Dapper;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;
using LicenciamentoSoftware.Domain.ValueObjects;
using Npgsql;

namespace LicenciamentoSoftware.Infrastructure.Persistence.Repositories;

/// <summary>
/// Contratos e títulos do módulo financeiro (Fase 1, tarefas
/// 1.1 a 1.6).
/// Leituras abrem conexão própria (padrão do projeto); escritas
/// participam da conexão/transação da unidade de trabalho para
/// contrato + régua + trilha gravarem atomicamente.
/// </summary>
public sealed class ContratoRepository(DbConnectionFactory factory) : IContratoRepository
{
    private readonly DbConnectionFactory _factory = factory;

    // Principal abatido líquido de um título (tarefa 2.2,
    // decisão E3): decomposição da baixa com sinal do tipo
    // (estorno desfaz); lançamento anterior à Fase 2, sem
    // decomposição, conta pelo valor integral. Saldo do título
    // é valor menos isto — juros/multa abatidos não abatem
    // principal. Fragmento sempre concatenado com separador
    // explícito (lição da PR #313).
    private const string SqlPrincipalAbatido = """
        COALESCE((SELECT SUM(COALESCE(
            CASE WHEN b.tipo = 'estorno'
                 THEN -b.valor_principal_centavos
                 ELSE b.valor_principal_centavos END,
            b.valor_centavos))
            FROM baixa b WHERE b.titulo_id = t.id), 0)
        """;

    // -----------------------------------------------------------------
    // Faturas (Fase 3, tarefa 3.4, decisões F4/F5). A fatura é
    // a fotografia imutável da emissão; status é derivado na
    // leitura do título/contrato, com o "hoje" em
    // America/Sao_Paulo (E7): renegociada quando há
    // substituta (ou o título está renegociado), paga quando
    // o principal foi abatido, cancelada quando título ou
    // contrato está cancelado, vencida depois do vencimento
    // e a_vencer nos demais casos. Baixa parcial mantém
    // a_vencer/vencida com o saldo reduzido.
    // -----------------------------------------------------------------
    private static readonly string SqlSaldoTitulo =
        "(t.valor_centavos -\n" + SqlPrincipalAbatido + "\n)::bigint";

    private static string SqlStatusFatura(string alias) =>
        "CASE\n"
        + "    WHEN EXISTS (SELECT 1 FROM fatura fs\n"
        + "                 WHERE fs.fatura_origem_id = " + alias + ".id)\n"
        + "         OR t.status = 'renegociado' THEN 'renegociada'\n"
        + "    WHEN t.status = 'baixado'\n"
        + "         OR (" + SqlSaldoTitulo + " <= 0\n"
        + "             AND t.status <> 'cancelado') THEN 'paga'\n"
        + "    WHEN t.status = 'cancelado'\n"
        + "         OR c.status = 'cancelado' THEN 'cancelada'\n"
        + "    WHEN t.vencimento <\n"
        + "         (now() AT TIME ZONE 'America/Sao_Paulo')::date\n"
        + "        THEN 'vencida'\n"
        + "    ELSE 'a_vencer'\n"
        + "END";

    private static readonly string SqlFatura =
        "SELECT f.id AS \"Id\",\n"
        + "       f.contrato_id AS \"ContratoId\",\n"
        + "       f.titulo_id AS \"TituloId\",\n"
        + "       f.cliente_final_id AS \"ClienteFinalId\",\n"
        + "       f.fatura_origem_id AS \"FaturaOrigemId\",\n"
        + "       fo.numero AS \"FaturaOrigemNumero\",\n"
        + "       sub.id AS \"SubstituidaPorId\",\n"
        + "       sub.numero AS \"SubstituidaPorNumero\",\n"
        + "       (SELECT COUNT(*)::integer FROM fatura fs\n"
        + "        WHERE fs.fatura_origem_id = f.id)\n"
        + "           AS \"QuantidadeSubstitutas\",\n"
        + "       f.sequencia AS \"Sequencia\",\n"
        + "       f.numero AS \"Numero\",\n"
        + "       f.competencia_mes AS \"CompetenciaMes\",\n"
        + "       f.competencia_ano AS \"CompetenciaAno\",\n"
        + "       f.emissor_nome AS \"EmissorNome\",\n"
        + "       f.emissor_documento AS \"EmissorDocumento\",\n"
        + "       f.emissor_tipo_inscricao AS \"EmissorTipoInscricao\",\n"
        + "       f.emissor_email AS \"EmissorEmail\",\n"
        + "       f.cliente_final_nome AS \"ClienteFinalNome\",\n"
        + "       f.cliente_final_documento AS \"ClienteFinalDocumento\",\n"
        + "       f.cliente_final_email AS \"ClienteFinalEmail\",\n"
        + "       f.item_descricao AS \"ItemDescricao\",\n"
        + "       f.titulo_numero AS \"TituloNumero\",\n"
        + "       f.titulo_tipo AS \"TituloTipo\",\n"
        + "       f.quantidade AS \"Quantidade\",\n"
        + "       f.preco_unitario_centavos AS \"PrecoUnitarioCentavos\",\n"
        + "       f.meses AS \"Meses\",\n"
        + "       f.desconto_percentual AS \"DescontoPercentual\",\n"
        + "       f.valor_centavos AS \"ValorCentavos\",\n"
        + "       " + SqlSaldoTitulo + " AS \"SaldoCentavos\",\n"
        + "       f.periodo_inicio::timestamp AS \"PeriodoInicio\",\n"
        + "       f.periodo_fim::timestamp AS \"PeriodoFim\",\n"
        + "       f.vencimento::timestamp AS \"Vencimento\",\n"
        + "       f.multa_percentual AS \"MultaPercentual\",\n"
        + "       f.juros_mensal_percentual AS \"JurosMensalPercentual\",\n"
        + "       " + SqlStatusFatura("f") + " AS \"Status\",\n"
        + "       t.status AS \"TituloStatus\",\n"
        + "       f.emitido_em AS \"EmitidoEm\",\n"
        // Primeiro envio registrado (tarefa 3.5):
        // aviso automático enviado ou reenvio manual
        // com sucesso na trilha — marca emitida →
        // enviada sem gravar status (spec 3.5).
        + "       (SELECT MIN(envio.criado_em) FROM (\n"
        + "            SELECT ac.criado_em FROM aviso_cobranca ac\n"
        + "            WHERE ac.titulo_id = f.titulo_id\n"
        + "              AND ac.resultado = 'enviado'\n"
        + "            UNION ALL\n"
        + "            SELECT et.criado_em FROM evento_trilha et\n"
        + "            WHERE et.titulo_id = f.titulo_id\n"
        + "              AND et.tipo_evento = 'fatura_reenviada'\n"
        + "              AND et.dados_depois ->> 'Resultado'\n"
        + "                  = 'enviado') envio)\n"
        + "           AS \"PrimeiroEnvioEm\",\n"
        // Referência fiscal do vendedor (tarefa 3.6):
        // único campo que muda depois da emissão;
        // nulo = não informada, nada inventado.
        + "       f.referencia_fiscal_tipo\n"
        + "           AS \"ReferenciaFiscalTipo\",\n"
        + "       f.referencia_fiscal_numero\n"
        + "           AS \"ReferenciaFiscalNumero\",\n"
        + "       f.referencia_fiscal_atualizada_em\n"
        + "           AS \"ReferenciaFiscalAtualizadaEm\",\n"
        // Cobrança Pix da fatura (Fase 4, tarefa 4.3):
        // estado/ambiente/valor/validade/última falha
        // para a tela — sem copia-e-cola nem credencial.
        + "       cp.estado AS \"PixEstado\",\n"
        + "       cp.ambiente AS \"PixAmbiente\",\n"
        + "       cp.valor_centavos AS \"PixValorCentavos\",\n"
        + "       cp.validade_ate AS \"PixValidadeAte\",\n"
        + "       cp.ultimo_erro_mensagem AS \"PixUltimoErro\"\n"
        + "FROM fatura f\n"
        + "JOIN titulo t ON t.id = f.titulo_id\n"
        + "JOIN contrato c ON c.id = f.contrato_id\n"
        + "LEFT JOIN cobranca_pix cp ON cp.fatura_id = f.id\n"
        + "LEFT JOIN fatura fo ON fo.id = f.fatura_origem_id\n"
        + "LEFT JOIN LATERAL (\n"
        + "    SELECT fs.id, fs.numero FROM fatura fs\n"
        + "    WHERE fs.fatura_origem_id = f.id\n"
        + "    ORDER BY fs.sequencia LIMIT 1\n"
        + ") sub ON TRUE\n";


    // Lançamentos de títulos na decomposição da E3, já com
    // sinal (estorno negativo), para a função pura de domínio
    // calcular os encargos abertos na leitura.
    private const string SqlLancamentos = """
        SELECT b.titulo_id AS "TituloId",
               b.data_baixa::timestamp AS "Data",
               (CASE WHEN b.tipo = 'estorno'
                     THEN -COALESCE(b.valor_juros_centavos, 0)
                     ELSE COALESCE(b.valor_juros_centavos, 0)
                END)::bigint AS "JurosCentavos",
               (CASE WHEN b.tipo = 'estorno'
                     THEN -COALESCE(b.valor_multa_centavos, 0)
                     ELSE COALESCE(b.valor_multa_centavos, 0)
                END)::bigint AS "MultaCentavos",
               COALESCE(
                   CASE WHEN b.tipo = 'estorno'
                        THEN -b.valor_principal_centavos
                        ELSE b.valor_principal_centavos END,
                   b.valor_centavos)::bigint AS "PrincipalCentavos"
        FROM baixa b
        WHERE b.titulo_id = ANY(@Ids)
        ORDER BY b.data_baixa, b.criado_em
        """;

    // Público porque o Dapper materializa por reflexão de outro
    // assembly — tipo privado aninhado não é acessível a ele.
    public sealed record LinhaLancamento(
        Guid TituloId,
        DateTime Data,
        long JurosCentavos,
        long MultaCentavos,
        long PrincipalCentavos);

    private static async Task<List<LinhaLancamento>> ObterLancamentosAsync(
        System.Data.IDbConnection conn, Guid[] tituloIds,
        CancellationToken ct, IDbTransaction? transaction = null)
    {
        if (tituloIds.Length == 0)
            return [];
        var itens = await conn.QueryAsync<LinhaLancamento>(
            new CommandDefinition(SqlLancamentos,
                new { Ids = tituloIds }, transaction: transaction,
                cancellationToken: ct));
        return itens.AsList();
    }

    private static List<LancamentoEncargos> LancamentosDe(
        List<LinhaLancamento> lancamentos, Guid tituloId)
        => lancamentos
            .Where(l => l.TituloId == tituloId)
            .Select(l => new LancamentoEncargos(
                l.Data, l.JurosCentavos, l.MultaCentavos,
                l.PrincipalCentavos))
            .ToList();

    public async Task<bool> ModuloFinanceiroAtivoAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        const string sql = """
            SELECT modulo_financeiro_ativo FROM cliente WHERE id = @IdCliente
            """;
        using var conn = _factory.CreateConnection();
        var ativo = await conn.QueryFirstOrDefaultAsync<bool?>(
            new CommandDefinition(sql, new { IdCliente = idCliente }, cancellationToken: ct));
        return ativo ?? false;
    }

    /// <summary>
    /// Lote da varredura diária da geração automática (Fase 3,
    /// tarefa 3.1): assinatura não cancelada/encerrada de
    /// vendedor com o módulo ligado (F1 — sem interruptor do
    /// vendedor; flag do módulo desligada não entra), em ordem
    /// de id depois do cursor, para não carregar a carteira
    /// inteira. Compra única nunca entra (F2) e inadimplência
    /// não é filtro: título vencido não bloqueia a geração.
    /// </summary>
    public async Task<IReadOnlyList<ContratoGeracaoAutomaticaResult>>
        ListarContratosGeracaoAutomaticaAsync(
            Guid? depoisDeContratoId, int tamanhoLote,
            CancellationToken ct = default)
    {
        var sql = """
            SELECT c.id_cliente AS "IdCliente",
                   c.id         AS "ContratoId",
                   c.antecedencia_geracao_dias
                                AS "AntecedenciaGeracaoDias"
            FROM contrato c
            JOIN cliente v ON v.id = c.id_cliente
            WHERE v.modulo_financeiro_ativo = TRUE
              AND c.tipo = 'assinatura'
              AND c.status NOT IN ('cancelado', 'encerrado')
            """;
        if (depoisDeContratoId is not null)
            sql += "\n  AND c.id > @DepoisDeContratoId";
        sql += "\nORDER BY c.id\nLIMIT @TamanhoLote";

        var parametros = new DynamicParameters();
        parametros.Add("TamanhoLote", tamanhoLote);
        if (depoisDeContratoId is not null)
            parametros.Add("DepoisDeContratoId", depoisDeContratoId.Value);

        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<ContratoGeracaoAutomaticaResult>(
            new CommandDefinition(sql, parametros,
                cancellationToken: ct));
        return itens.AsList();
    }

    /// <summary>
    /// Lote da varredura diária da detecção automática dos
    /// estágios 1 e 2 (Fase 3, tarefa 3.2, decisões F1/F7):
    /// todo contrato do módulo — assinatura ou compra única,
    /// a régua vale para os dois — de vendedor com o módulo
    /// ligado (flag desligada não entra), não cancelado, com
    /// título aberto vencido na data de referência ou com
    /// transição 1/2 registrada e ainda sem retorno a
    /// a_vencer (o episódio precisa fechar quando o pagamento
    /// regulariza, inclusive em contrato encerrado). Ordem de
    /// id depois do cursor, sem carregar a carteira inteira.
    /// O saldo exato e o estágio são recalculados no serviço
    /// pela função pura da régua; aqui é só o filtro grosso.
    /// </summary>
    public async Task<IReadOnlyList<ContratoDeteccaoEstagiosResult>>
        ListarContratosDeteccaoEstagiosAsync(
            DateTime dataReferencia, Guid? depoisDeContratoId,
            int tamanhoLote, CancellationToken ct = default)
    {
        var sql = """
            SELECT c.id_cliente AS "IdCliente",
                   c.id         AS "ContratoId"
            FROM contrato c
            JOIN cliente v ON v.id = c.id_cliente
            WHERE v.modulo_financeiro_ativo = TRUE
              AND c.status <> 'cancelado'
              AND (
                EXISTS (
                    SELECT 1 FROM titulo t
                    WHERE t.contrato_id = c.id
                      AND t.status = 'aberto'
                      AND t.vencimento < @DataReferencia::date)
                OR EXISTS (
                    SELECT 1 FROM evento_trilha e
                    WHERE e.contrato_id = c.id
                      AND e.tipo_evento = 'transicao_estagio'
                      AND e.dados_depois->>'Estagio' ~ '^[0-9]+$'
                      AND (e.dados_depois->>'Estagio')::int IN (1, 2)
                      AND NOT EXISTS (
                          SELECT 1 FROM evento_trilha r
                          WHERE r.contrato_id = c.id
                            AND r.tipo_evento = 'transicao_estagio'
                            AND r.dados_depois->>'Estagio' = '0'
                            AND (r.criado_em, r.id)
                                > (e.criado_em, e.id))))
            """;
        if (depoisDeContratoId is not null)
            sql += "\n  AND c.id > @DepoisDeContratoId";
        sql += "\nORDER BY c.id\nLIMIT @TamanhoLote";

        var parametros = new DynamicParameters();
        parametros.Add("DataReferencia", dataReferencia.Date);
        parametros.Add("TamanhoLote", tamanhoLote);
        if (depoisDeContratoId is not null)
            parametros.Add("DepoisDeContratoId", depoisDeContratoId.Value);

        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<ContratoDeteccaoEstagiosResult>(
            new CommandDefinition(sql, parametros,
                cancellationToken: ct));
        return itens.AsList();
    }

    /// <summary>
    /// Última transição de estágio registrada na trilha
    /// (tarefa 3.2), tenant-scoped: é o estado do episódio
    /// corrente (1/2 em atraso, 0 já retornado a a_vencer).
    /// </summary>
    public async Task<UltimaTransicaoEstagioResult?>
        ObterUltimaTransicaoEstagioAsync(
            Guid idCliente, Guid contratoId,
            CancellationToken ct = default)
    {
        const string sql = """
            SELECT (e.dados_depois->>'Estagio')::int AS "Estagio",
                   e.titulo_id                       AS "TituloId",
                   (e.dados_depois->>'DataReferencia')::date::timestamp
                                                     AS "DataReferencia"
            FROM evento_trilha e
            JOIN contrato c ON c.id = e.contrato_id
            WHERE e.contrato_id = @ContratoId
              AND c.id_cliente = @IdCliente
              AND e.tipo_evento = 'transicao_estagio'
              AND e.dados_depois->>'Estagio' ~ '^[0-9]+$'
            ORDER BY e.criado_em DESC, e.id DESC
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<UltimaTransicaoEstagioResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, ContratoId = contratoId },
                cancellationToken: ct));
    }

    /// <summary>
    /// Grava a transição de estágio detectada na trilha com
    /// ator "sistema" (tarefa 3.2, spec 4.5), na transação,
    /// só se ainda não registrada neste episódio: mesmo
    /// título com estágio maior ou igual já registrado (e sem
    /// retorno a a_vencer depois dele) é no-op, e retorno sem
    /// episódio aberto também. A trava consultiva por contrato
    /// serializa rodadas concorrentes do job — sem ela, duas
    /// detecções simultâneas poderiam duplicar a trilha, já
    /// que não há tabela nova com unicidade (a trilha é o
    /// registro). Devolve true só quando gravou.
    /// </summary>
    public async Task<bool> RegistrarTransicaoEstagioAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid? tituloId, int estagio,
        string descricao, string dadosDepoisJson,
        CancellationToken ct = default)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock("
            + "hashtextextended(@ContratoId::text, 0))",
            new { ContratoId = contratoId },
            transaction: transaction, cancellationToken: ct));

        bool jaRegistrada;
        if (estagio == 0)
        {
            // Retorno só fecha episódio aberto: a última
            // transição precisa ser 1/2.
            const string sqlUltima = """
                SELECT (dados_depois->>'Estagio')::int
                FROM evento_trilha
                WHERE contrato_id = @ContratoId
                  AND tipo_evento = 'transicao_estagio'
                  AND dados_depois->>'Estagio' ~ '^[0-9]+$'
                ORDER BY criado_em DESC, id DESC
                LIMIT 1
                """;
            var ultima = await connection.QueryFirstOrDefaultAsync<int?>(
                new CommandDefinition(sqlUltima,
                    new { ContratoId = contratoId },
                    transaction: transaction, cancellationToken: ct));
            jaRegistrada = ultima is null or 0;
        }
        else
        {
            const string sqlExiste = """
                SELECT EXISTS (
                    SELECT 1 FROM evento_trilha e
                    WHERE e.contrato_id = @ContratoId
                      AND e.tipo_evento = 'transicao_estagio'
                      AND e.titulo_id = @TituloId
                      AND e.dados_depois->>'Estagio' ~ '^[0-9]+$'
                      AND (e.dados_depois->>'Estagio')::int >= @Estagio
                      AND (e.dados_depois->>'Estagio')::int IN (1, 2)
                      AND NOT EXISTS (
                          SELECT 1 FROM evento_trilha r
                          WHERE r.contrato_id = @ContratoId
                            AND r.tipo_evento = 'transicao_estagio'
                            AND r.dados_depois->>'Estagio' = '0'
                            AND (r.criado_em, r.id)
                                > (e.criado_em, e.id)))
                """;
            jaRegistrada = await connection.QuerySingleAsync<bool>(
                new CommandDefinition(sqlExiste,
                    new
                    {
                        ContratoId = contratoId,
                        TituloId = tituloId,
                        Estagio = estagio,
                    },
                    transaction: transaction, cancellationToken: ct));
        }
        if (jaRegistrada)
            return false;

        if (tituloId is { } titulo)
        {
            await InserirEventoTrilhaTituloAsync(
                connection, transaction, contratoId, titulo,
                "transicao_estagio", descricao,
                atorUsuarioId: null, dadosDepoisJson, "sistema", ct);
        }
        else
        {
            await InserirEventoTrilhaAsync(
                connection, transaction, contratoId,
                "transicao_estagio", descricao,
                atorUsuarioId: null, dadosDepoisJson, "sistema", ct);
        }
        return true;
    }

    /// <summary>
    /// Lote da varredura diária da aplicação automática dos
    /// estágios 3 (restrito) e 4 (suspenso) (Fase 5, tarefa
    /// 5.4, decisão H2): todo contrato do módulo — assinatura
    /// ou compra única — de vendedor com o módulo ligado
    /// (flag desligada não entra), não cancelado/encerrado,
    /// com título aberto vencido na data de referência. Sem
    /// flag do vendedor: a automação é da plataforma, para
    /// todos, nos dois modos históricos gravados no contrato.
    /// Ordem de id depois do cursor, sem carregar a carteira
    /// inteira. O estágio exato, o aviso de tolerância e a
    /// idempotência são conferidos no serviço e de novo na
    /// transação do registro; aqui é só o filtro grosso.
    /// </summary>
    public async Task<IReadOnlyList<ContratoAplicacaoEstagiosResult>>
        ListarContratosAplicacaoEstagiosAsync(
            DateTime dataReferencia, Guid? depoisDeContratoId,
            int tamanhoLote, CancellationToken ct = default)
    {
        var sql = """
            SELECT c.id_cliente AS "IdCliente",
                   c.id         AS "ContratoId"
            FROM contrato c
            JOIN cliente v ON v.id = c.id_cliente
            WHERE v.modulo_financeiro_ativo = TRUE
              AND c.status NOT IN ('cancelado', 'encerrado')
              AND EXISTS (
                SELECT 1 FROM titulo t
                WHERE t.contrato_id = c.id
                  AND t.status = 'aberto'
                  AND t.vencimento < @DataReferencia::date)
            """;
        if (depoisDeContratoId is not null)
            sql += "\n  AND c.id > @DepoisDeContratoId";
        sql += "\nORDER BY c.id\nLIMIT @TamanhoLote";

        var parametros = new DynamicParameters();
        parametros.Add("DataReferencia", dataReferencia.Date);
        parametros.Add("TamanhoLote", tamanhoLote);
        if (depoisDeContratoId is not null)
            parametros.Add("DepoisDeContratoId", depoisDeContratoId.Value);

        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<ContratoAplicacaoEstagiosResult>(
            new CommandDefinition(sql, parametros,
                cancellationToken: ct));
        return itens.AsList();
    }

    /// <summary>
    /// Grava a aplicação automática do estágio 3 ou 4
    /// (tarefa 5.4, H2) na transação, com ator "sistema":
    /// trava consultiva por contrato serializa rodadas
    /// concorrentes; dentro da trava, confere de novo se já
    /// há estágio gravado maior ou igual (no-op idempotente,
    /// sem trilha duplicada) e se o aviso de tolerância já
    /// foi tentado para o título que manda — um dos marcos
    /// aceitos, qualquer resultado (enviado/falhou/
    /// suprimido: falha de e-mail não adia o efeito, F7, e
    /// opt-out não vira imunidade). Sem aviso tentado, nada
    /// grava: estágio automático nunca entra antes do aviso
    /// de tolerância da tarefa 3.3. Aplicando, encerra a
    /// gravação anterior menor, grava a nova com origem
    /// automática e o título que mandou, e o evento de
    /// trilha 'estagio_aplicado_automatico', tudo na mesma
    /// transação.
    /// </summary>
    public async Task<AplicacaoEstagioAutomaticoRegistro>
        RegistrarAplicacaoEstagioAutomaticoAsync(
            IDbConnection connection, IDbTransaction transaction,
            Guid contratoId, Guid tituloId, int estagio,
            IReadOnlyList<string> marcosAvisoAceitos,
            string motivo, string descricao, string dadosDepoisJson,
            CancellationToken ct = default)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock("
            + "hashtextextended(@ContratoId::text, 0))",
            new { ContratoId = contratoId },
            transaction: transaction, cancellationToken: ct));

        const string sqlAtual = """
            SELECT estagio FROM confirmacao_estagio
            WHERE contrato_id = @ContratoId
              AND encerrado_em IS NULL
            ORDER BY confirmado_em DESC
            LIMIT 1
            """;
        var atual = await connection.QueryFirstOrDefaultAsync<int?>(
            new CommandDefinition(sqlAtual,
                new { ContratoId = contratoId },
                transaction: transaction, cancellationToken: ct));
        if ((atual ?? 0) >= estagio)
            return AplicacaoEstagioAutomaticoRegistro.JaAplicado;

        const string sqlAviso = """
            SELECT EXISTS (
                SELECT 1 FROM aviso_cobranca
                WHERE titulo_id = @TituloId
                  AND marco = ANY(@Marcos)
                  AND canal = 'email')
            """;
        var avisado = await connection.QuerySingleAsync<bool>(
            new CommandDefinition(sqlAviso,
                new
                {
                    TituloId = tituloId,
                    Marcos = marcosAvisoAceitos.ToArray(),
                },
                transaction: transaction, cancellationToken: ct));
        if (!avisado)
        {
            return AplicacaoEstagioAutomaticoRegistro
                .SemAvisoTolerancia;
        }

        await EncerrarConfirmacaoAtivaAsync(
            connection, transaction, contratoId,
            "substituida_por_aplicacao_automatica_maior", ct);
        await InserirConfirmacaoEstagioAsync(
            connection, transaction, contratoId, estagio,
            confirmadoPorUsuarioId: null, motivo,
            devolucaoProporcionalCentavos: null,
            origem: "automatica", tituloId: tituloId, ct: ct);
        await InserirEventoTrilhaTituloAsync(
            connection, transaction, contratoId, tituloId,
            "estagio_aplicado_automatico", descricao,
            atorUsuarioId: null, dadosDepoisJson, "sistema", ct);
        return AplicacaoEstagioAutomaticoRegistro.Aplicado;
    }

    /// <summary>
    /// Lote da varredura diária dos avisos automáticos de
    /// cobrança (Fase 3, tarefa 3.3, decisões F1/F3):
    /// todo contrato do módulo — assinatura ou compra
    /// única — de vendedor com o módulo ligado (flag
    /// desligada não entra), não cancelado/encerrado, com
    /// título aberto cujo marco pode estar vigente na
    /// data de referência: do aviso de 5 dias antes do
    /// vencimento até a véspera da suspensão (vencimento
    /// + dias até suspensão da régua vigente). Ordem de
    /// id depois do cursor, sem carregar a carteira
    /// inteira. O marco exato, o saldo e a idempotência
    /// são conferidos no serviço; aqui é o filtro grosso.
    /// </summary>
    public async Task<IReadOnlyList<ContratoAvisoCobrancaResult>>
        ListarContratosAvisosCobrancaAsync(
            DateTime dataReferencia, Guid? depoisDeContratoId,
            int tamanhoLote, CancellationToken ct = default)
    {
        var sql = """
            SELECT c.id_cliente AS "IdCliente",
                   c.id         AS "ContratoId"
            FROM contrato c
            JOIN cliente v ON v.id = c.id_cliente
            JOIN LATERAL (
                SELECT dias_ate_suspensao
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL
                       OR vigencia_fim >= CURRENT_DATE)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            WHERE v.modulo_financeiro_ativo = TRUE
              AND c.status NOT IN ('cancelado', 'encerrado')
              AND EXISTS (
                SELECT 1 FROM titulo t
                WHERE t.contrato_id = c.id
                  AND t.status = 'aberto'
                  AND t.vencimento <= @DataReferencia::date + 5
                  AND t.vencimento + cr.dias_ate_suspensao
                      > @DataReferencia::date)
            """;
        if (depoisDeContratoId is not null)
            sql += "\n  AND c.id > @DepoisDeContratoId";
        sql += "\nORDER BY c.id\nLIMIT @TamanhoLote";

        var parametros = new DynamicParameters();
        parametros.Add("DataReferencia", dataReferencia.Date);
        parametros.Add("TamanhoLote", tamanhoLote);
        if (depoisDeContratoId is not null)
            parametros.Add("DepoisDeContratoId", depoisDeContratoId.Value);

        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<ContratoAvisoCobrancaResult>(
            new CommandDefinition(sql, parametros,
                cancellationToken: ct));
        return itens.AsList();
    }

    /// <summary>
    /// Dados de envio do aviso de um contrato (tarefa
    /// 3.3, decisão F3), tenant-scoped: vendedor (nome e
    /// responder-para) e cliente final (destinatário e
    /// opt-out). Contrato de outro vendedor é null.
    /// </summary>
    public async Task<DadosAvisoContratoResult?>
        ObterDadosAvisoAsync(
            Guid idCliente, Guid contratoId,
            CancellationToken ct = default)
    {
        const string sql = """
            SELECT v.razao_social       AS "VendedorNome",
                   v.email              AS "VendedorEmail",
                   cf.id                AS "ClienteFinalId",
                   cf.razao_social      AS "ClienteFinalNome",
                   cf.email             AS "ClienteFinalEmail",
                   cf.email_cobranca    AS "EmailCobranca",
                   COALESCE(cf.avisos_cobranca_opt_out, FALSE)
                                        AS "AvisosOptOut",
                   a.titulo             AS "AplicativoTitulo"
            FROM contrato c
            JOIN cliente v ON v.id = c.id_cliente
            LEFT JOIN cliente_final cf
                   ON cf.id = c.cliente_final_id
                  AND cf.id_cliente = c.id_cliente
            LEFT JOIN licenca l   ON l.id = c.licenca_id
            LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
            WHERE c.id = @ContratoId AND c.id_cliente = @IdCliente
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<DadosAvisoContratoResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, ContratoId = contratoId },
                cancellationToken: ct));
    }

    /// <summary>
    /// Trava consultiva por (título, marco) na transação
    /// do aviso (tarefa 3.3): serializa rodadas
    /// concorrentes do job para o mesmo aviso não sair
    /// duas vezes enquanto uma rodada envia e registra.
    /// </summary>
    public async Task TravarAvisoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string marco,
        CancellationToken ct = default)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock("
            + "hashtextextended(@Chave, 0))",
            new
            {
                Chave = tituloId.ToString(
                    "D", System.Globalization.CultureInfo.InvariantCulture)
                    + ":" + marco,
            },
            transaction: transaction, cancellationToken: ct));
    }

    public async Task<bool> ExisteAvisoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string marco,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM aviso_cobranca
                WHERE titulo_id = @TituloId
                  AND marco = @Marco
                  AND canal = 'email')
            """;
        return await connection.QuerySingleAsync<bool>(
            new CommandDefinition(sql,
                new { TituloId = tituloId, Marco = marco },
                transaction: transaction, cancellationToken: ct));
    }

    /// <summary>
    /// Grava a tentativa de aviso e o evento de trilha
    /// 'aviso_cobranca' com ator "sistema" na mesma
    /// transação (tarefa 3.3, spec 4.5). A unicidade
    /// (título, marco, canal) decide: conflito é no-op
    /// sem trilha duplicada, devolvendo false.
    /// </summary>
    public async Task<bool> RegistrarAvisoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        AvisoCobrancaRegistro aviso, string descricao,
        string dadosDepoisJson,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO aviso_cobranca
                (id_cliente, contrato_id, titulo_id,
                 cliente_final_id, marco, canal, destinatario,
                 resultado, motivo, valor_centavos, vencimento,
                 data_marco, data_referencia, proximo_estagio,
                 proximo_marco_em)
            VALUES
                (@IdCliente, @ContratoId, @TituloId,
                 @ClienteFinalId, @Marco, 'email', @Destinatario,
                 @Resultado, @Motivo, @ValorCentavos,
                 @Vencimento::date, @DataMarco::date,
                 @DataReferencia::date, @ProximoEstagio,
                 @ProximoMarcoEm::date)
            ON CONFLICT (titulo_id, marco, canal) DO NOTHING
            """;
        var gravados = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    aviso.IdCliente,
                    aviso.ContratoId,
                    aviso.TituloId,
                    aviso.ClienteFinalId,
                    aviso.Marco,
                    aviso.Destinatario,
                    aviso.Resultado,
                    aviso.Motivo,
                    aviso.ValorCentavos,
                    Vencimento = aviso.Vencimento.Date,
                    DataMarco = aviso.DataMarco.Date,
                    DataReferencia = aviso.DataReferencia.Date,
                    aviso.ProximoEstagio,
                    ProximoMarcoEm = aviso.ProximoMarcoEm?.Date,
                },
                transaction: transaction, cancellationToken: ct));
        if (gravados == 0)
            return false;

        await InserirEventoTrilhaTituloAsync(
            connection, transaction, aviso.ContratoId,
            aviso.TituloId, "aviso_cobranca", descricao,
            atorUsuarioId: null, dadosDepoisJson, "sistema", ct);
        return true;
    }

    /// <summary>
    /// Último aviso de cada contrato do vendedor (tarefa
    /// 3.3, decisão F7), para a Inadimplência mostrar
    /// falha/supressão. Tenant-scoped pelo id_cliente
    /// gravado no aviso.
    /// </summary>
    public async Task<IReadOnlyList<UltimoAvisoContratoResult>>
        ListarUltimosAvisosAsync(
            Guid idCliente, IReadOnlyList<Guid> contratoIds,
            CancellationToken ct = default)
    {
        if (contratoIds.Count == 0)
            return [];
        const string sql = """
            SELECT DISTINCT ON (contrato_id)
                   contrato_id  AS "ContratoId",
                   marco        AS "Marco",
                   resultado    AS "Resultado",
                   motivo       AS "Motivo",
                   destinatario AS "Destinatario",
                   criado_em    AS "CriadoEm"
            FROM aviso_cobranca
            WHERE id_cliente = @IdCliente
              AND contrato_id = ANY(@ContratoIds)
            ORDER BY contrato_id, criado_em DESC, id DESC
            """;
        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<UltimoAvisoContratoResult>(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    ContratoIds = contratoIds.ToArray(),
                },
                cancellationToken: ct));
        return itens.AsList();
    }

    /// <summary>
    /// Corrige e-mail de cobrança/opt-out do cliente
    /// final do vendedor (tarefa 3.3, F3/LGPD), na
    /// transação. A data do opt-out grava quando ele é
    /// registrado e limpa quando é removido.
    /// </summary>
    public async Task<bool> AtualizarAvisosClienteFinalAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, Guid clienteFinalId,
        string? emailCobranca, bool avisosOptOut,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE cliente_final
            SET email_cobranca = @EmailCobranca,
                avisos_cobranca_opt_out = @AvisosOptOut,
                avisos_cobranca_opt_out_em =
                    CASE WHEN @AvisosOptOut THEN now() ELSE NULL END
            WHERE id = @ClienteFinalId
              AND id_cliente = @IdCliente
            """;
        var atualizados = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    ClienteFinalId = clienteFinalId,
                    EmailCobranca = emailCobranca,
                    AvisosOptOut = avisosOptOut,
                },
                transaction: transaction, cancellationToken: ct));
        return atualizados > 0;
    }

    /// <summary>
    /// Dados da régua de um contrato do vendedor (tarefa 2.1):
    /// prazos vigentes da configuracao_regua do contrato (a
    /// versão mais recente em vigência — mudar prazo é gravar
    /// versão nova, e a leitura seguinte já recalcula), modo
    /// de aplicação (E2), adiamento de fim de semana (E7) e
    /// títulos abertos com saldo. Tenant-scoped: contrato de
    /// outro vendedor é null, sem vazar existência.
    /// </summary>
    public async Task<DadosReguaContratoResult?> ObterDadosReguaAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default)
    {
        using var conn = _factory.CreateConnection();
        return await ObterDadosReguaCoreAsync(
            conn, null, idCliente, contratoId, ct);
    }

    public async Task<DadosReguaContratoResult?>
        ObterDadosReguaTransacaoAsync(
            IDbConnection connection, IDbTransaction transaction,
            Guid idCliente, Guid contratoId,
            CancellationToken ct = default)
        => await ObterDadosReguaCoreAsync(
            connection, transaction, idCliente, contratoId, ct);

    /// <summary>
    /// Contratos do vendedor para a lista de inadimplência
    /// (tarefa 2.6): mesma leitura da régua de cada contrato —
    /// calculado/aplicado são derivados no handler.
    /// </summary>
    public async Task<IReadOnlyList<DadosReguaContratoResult>>
        ListarDadosReguaContratosAsync(
            Guid idCliente, CancellationToken ct = default)
    {
        const string sql = """
            SELECT id FROM contrato
            WHERE id_cliente = @IdCliente AND status <> 'encerrado'
            ORDER BY criado_em
            """;
        using var conn = _factory.CreateConnection();
        var ids = (await conn.QueryAsync<Guid>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente },
                cancellationToken: ct))).AsList();
        var itens = new List<DadosReguaContratoResult>();
        foreach (var contratoId in ids)
        {
            var dados = await ObterDadosReguaAsync(
                idCliente, contratoId, ct);
            if (dados is not null)
                itens.Add(dados);
        }
        return itens;
    }

    /// <summary>
    /// Dados do cancelamento confirmado (tarefa 2.6, E5):
    /// política de devolução, horizonte do contrato e principal
    /// já baixado líquido de estornos, para a devolução
    /// proporcional registrada. Tenant-scoped.
    /// </summary>
    public async Task<DadosCancelamentoResult?>
        ObterDadosCancelamentoAsync(
            Guid idCliente, Guid contratoId,
            CancellationToken ct = default)
    {
        const string sql = """
            SELECT c.tipo                AS "Tipo",
                   c.periodicidade       AS "Periodicidade",
                   c.numero_parcelas     AS "NumeroParcelas",
                   c.data_inicio::timestamp AS "DataInicio",
                   c.politica_devolucao  AS "PoliticaDevolucao",
                   COALESCE((SELECT SUM(COALESCE(
                       CASE WHEN b.tipo = 'estorno'
                            THEN -b.valor_principal_centavos
                            ELSE b.valor_principal_centavos END,
                       b.valor_centavos))
                       FROM baixa b
                       JOIN titulo t ON t.id = b.titulo_id
                       WHERE t.contrato_id = c.id), 0)::bigint
                                         AS "TotalPagoPrincipalCentavos"
            FROM contrato c
            WHERE c.id = @ContratoId AND c.id_cliente = @IdCliente
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<DadosCancelamentoResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, ContratoId = contratoId },
                cancellationToken: ct));
    }

    private static async Task<DadosReguaContratoResult?> ObterDadosReguaCoreAsync(
        IDbConnection conn, IDbTransaction? transaction,
        Guid idCliente, Guid contratoId, CancellationToken ct)
    {
        const string sqlContrato = """
            SELECT c.status                    AS "StatusContrato",
                   cr.dias_carencia            AS "DiasCarencia",
                   cr.dias_ate_restrito        AS "DiasAteRestrito",
                   cr.dias_ate_suspensao       AS "DiasAteSuspensao",
                   cr.prazo_x_dias             AS "PrazoXDias",
                   cr.dias_ate_cancelamento    AS "DiasAteCancelamento",
                   c.modo_aplicacao_estagios   AS "ModoAplicacaoEstagios",
                   c.adiar_efeito_fim_semana   AS "AdiarEfeitoFimSemana",
                   cr.multa_percentual         AS "MultaPercentual",
                   cr.juros_mensal_percentual  AS "JurosMensalPercentual",
                   ce.estagio                  AS "EstagioConfirmado",
                   ce.id                       AS "ConfirmacaoId",
                   ce.confirmado_em            AS "ConfirmadoEm",
                   ce.motivo                   AS "ConfirmacaoMotivo",
                   c.cliente_nome              AS "ClienteNome",
                   a.titulo                    AS "AplicativoTitulo",
                   c.cliente_final_id          AS "ClienteFinalId",
                   cf.email_cobranca           AS "EmailCobranca",
                   COALESCE(cf.avisos_cobranca_opt_out, FALSE)
                                               AS "AvisosOptOut",
                   ce.devolucao_proporcional_centavos
                                               AS "DevolucaoProporcionalCentavos"
            FROM contrato c
            LEFT JOIN licenca l   ON l.id = c.licenca_id
            LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
            LEFT JOIN cliente_final cf
                   ON cf.id = c.cliente_final_id
                  AND cf.id_cliente = c.id_cliente
            LEFT JOIN LATERAL (
                SELECT id, estagio, confirmado_em, motivo,
                       devolucao_proporcional_centavos
                FROM confirmacao_estagio
                WHERE contrato_id = c.id AND encerrado_em IS NULL
                ORDER BY confirmado_em DESC
                LIMIT 1
            ) ce ON TRUE
            LEFT JOIN LATERAL (
                SELECT dias_carencia, dias_ate_restrito,
                       dias_ate_suspensao, prazo_x_dias,
                       dias_ate_cancelamento, multa_percentual,
                       juros_mensal_percentual
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            WHERE c.id = @ContratoId AND c.id_cliente = @IdCliente
            LIMIT 1
            """;
        var sqlTitulos = """
            SELECT t.id              AS "Id",
                   t.numero          AS "Numero",
                   t.vencimento::timestamp AS "Vencimento",
                   (t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                   )::bigint         AS "SaldoCentavos",
                   t.status          AS "Status"
            FROM titulo t
            WHERE t.contrato_id = @ContratoId
              AND t.status = 'aberto'
              AND t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                  > 0
            ORDER BY t.vencimento, t.numero
            """;
        var linha = await conn.QueryFirstOrDefaultAsync<LinhaDadosRegua>(
            new CommandDefinition(sqlContrato,
                new { IdCliente = idCliente, ContratoId = contratoId },
                transaction: transaction, cancellationToken: ct));
        if (linha is null
            || linha.DiasCarencia is null
            || linha.DiasAteRestrito is null
            || linha.DiasAteSuspensao is null
            || linha.PrazoXDias is null
            || linha.DiasAteCancelamento is null)
        {
            return null;
        }

        var titulos = (await conn.QueryAsync<TituloAbertoRegua>(
            new CommandDefinition(sqlTitulos,
                new { ContratoId = contratoId },
                transaction: transaction, cancellationToken: ct))).AsList();

        var lancamentos = await ObterLancamentosAsync(
            conn, titulos.Select(t => t.Id).ToArray(), ct, transaction);

        return new DadosReguaContratoResult(
            linha.StatusContrato,
            linha.DiasCarencia.Value,
            linha.DiasAteRestrito.Value,
            linha.DiasAteSuspensao.Value,
            linha.PrazoXDias.Value,
            linha.DiasAteCancelamento.Value,
            linha.ModoAplicacaoEstagios,
            linha.AdiarEfeitoFimSemana,
            titulos,
            linha.MultaPercentual ?? 0,
            linha.JurosMensalPercentual ?? 0,
            lancamentos
                .Select(l => new LancamentoTituloRegua(
                    l.TituloId,
                    new LancamentoEncargos(
                        l.Data, l.JurosCentavos, l.MultaCentavos,
                        l.PrincipalCentavos)))
                .ToList(),
            linha.EstagioConfirmado,
            linha.ConfirmacaoId,
            linha.ConfirmadoEm,
            linha.ConfirmacaoMotivo,
            contratoId,
            linha.ClienteNome,
            linha.AplicativoTitulo,
            linha.DevolucaoProporcionalCentavos,
            linha.ClienteFinalId,
            linha.EmailCobranca,
            linha.AvisosOptOut);
    }

    // Público porque o Dapper materializa por reflexão de outro
    // assembly — tipo privado aninhado não é acessível a ele.
    // Prazos anuláveis: contrato sem régua gravada devolve null
    // no método, nunca estágio com prazo inventado.
    public sealed record LinhaDadosRegua(
        string StatusContrato,
        int? DiasCarencia,
        int? DiasAteRestrito,
        int? DiasAteSuspensao,
        int? PrazoXDias,
        int? DiasAteCancelamento,
        string ModoAplicacaoEstagios,
        bool AdiarEfeitoFimSemana,
        decimal? MultaPercentual,
        decimal? JurosMensalPercentual,
        int? EstagioConfirmado,
        Guid? ConfirmacaoId,
        DateTime? ConfirmadoEm,
        string? ConfirmacaoMotivo,
        string? ClienteNome,
        string? AplicativoTitulo,
        Guid? ClienteFinalId,
        string? EmailCobranca,
        bool AvisosOptOut,
        long? DevolucaoProporcionalCentavos);

    public async Task<IReadOnlyList<ReguaSugestaoResult>> ListarReguaGlobalAsync(
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT periodicidade     AS "Periodicidade",
                   dias_carencia    AS "DiasCarencia",
                   dias_ate_restrito AS "DiasAteRestrito",
                   dias_ate_suspensao AS "DiasAteSuspensao",
                   prazo_x_dias     AS "PrazoXDias",
                   dias_ate_cancelamento AS "DiasAteCancelamento",
                   multa_percentual AS "MultaPercentual",
                   juros_mensal_percentual AS "JurosMensalPercentual"
            FROM configuracao_regua
            WHERE contrato_id IS NULL
              AND id_cliente IS NULL
              AND periodicidade IS NOT NULL
              AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
            ORDER BY dias_ate_suspensao
            """;
        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<ReguaSugestaoResult>(
            new CommandDefinition(sql, cancellationToken: ct));
        return itens.AsList();
    }

    public async Task<ReguaSugestaoResult?> BuscarReguaGlobalAsync(
        string periodicidade, CancellationToken ct = default)
    {
        const string sql = """
            SELECT periodicidade     AS "Periodicidade",
                   dias_carencia    AS "DiasCarencia",
                   dias_ate_restrito AS "DiasAteRestrito",
                   dias_ate_suspensao AS "DiasAteSuspensao",
                   prazo_x_dias     AS "PrazoXDias",
                   dias_ate_cancelamento AS "DiasAteCancelamento",
                   multa_percentual AS "MultaPercentual",
                   juros_mensal_percentual AS "JurosMensalPercentual"
            FROM configuracao_regua
            WHERE contrato_id IS NULL
              AND id_cliente IS NULL
              AND periodicidade = @Periodicidade
              AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
            ORDER BY vigencia_inicio DESC, criado_em DESC
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<ReguaSugestaoResult>(
            new CommandDefinition(sql,
                new { Periodicidade = periodicidade }, cancellationToken: ct));
    }

    private const string SqlLicencaDisponivel = """
        SELECT l.id                 AS "Id",
               a.titulo             AS "AplicativoTitulo",
               cf.id                AS "ClienteFinalId",
               cf.razao_social      AS "ClienteFinalRazaoSocial",
               cf.numero_inscricao  AS "ClienteFinalDocumento",
               cf.email             AS "ClienteFinalEmail",
               l.ativo              AS "Ativo",
               CASE WHEN lu.licenca_id IS NOT NULL THEN 'usuario'
                    WHEN li.licenca_id IS NOT NULL THEN 'instalacao'
               END                  AS "TipoContagemSugerido",
               COALESCE(lu.quantidade_maxima, li.quantidade_maxima)
                                    AS "QuantidadeSugerida",
               lp.data_fim          AS "VigenciaFim"
        FROM licenca l
        JOIN cliente_final cf ON cf.id = l.id_cliente_final
        JOIN aplicacao a      ON a.id = l.id_aplicativo
        LEFT JOIN licenca_usuarios   lu ON lu.licenca_id = l.id
        LEFT JOIN licenca_instalacao li ON li.licenca_id = l.id
        LEFT JOIN licenca_periodo    lp ON lp.licenca_id = l.id
        """;

    public async Task<LicencaDisponivelResult?> BuscarLicencaDoVendedorAsync(
        Guid idCliente, Guid licencaId, CancellationToken ct = default)
    {
        var sql = SqlLicencaDisponivel + "\n" + """
            WHERE l.id = @LicencaId AND l.id_cliente = @IdCliente
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<LicencaDisponivelResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, LicencaId = licencaId },
                cancellationToken: ct));
    }

    public async Task<IReadOnlyList<LicencaDisponivelResult>> ListarLicencasDisponiveisAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        // Decisão D1: só licença ativa ainda não vinculada a nenhum
        // contrato — nem ativo, nem cancelado, nem encerrado.
        var sql = SqlLicencaDisponivel + "\n" + """
            WHERE l.id_cliente = @IdCliente
              AND l.ativo = TRUE
              AND NOT EXISTS (
                    SELECT 1 FROM contrato c WHERE c.licenca_id = l.id)
            ORDER BY cf.razao_social, a.titulo
            """;
        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<LicencaDisponivelResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente }, cancellationToken: ct));
        return itens.AsList();
    }

    public async Task<bool> LicencaJaTemContratoAsync(
        Guid licencaId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM contrato WHERE licenca_id = @LicencaId)
            """;
        using var conn = _factory.CreateConnection();
        return await conn.ExecuteScalarAsync<bool>(
            new CommandDefinition(sql,
                new { LicencaId = licencaId }, cancellationToken: ct));
    }

    public async Task<PagedResult<ContratoResult>> ListarAsync(
        Guid idCliente, string? status, string? clienteFinal,
        string? periodicidade, int pagina, int tamanhoPagina,
        CancellationToken ct = default)
    {
        const string sqlCount = """
            SELECT COUNT(*) FROM contrato c
            WHERE c.id_cliente = @IdCliente
              AND (@Status IS NULL OR c.status = @Status)
              AND (@ClienteFinal IS NULL OR c.cliente_nome ILIKE '%' || @ClienteFinal || '%')
              AND (@Periodicidade IS NULL OR c.periodicidade = @Periodicidade)
            """;
        const string sqlItens = """
            SELECT c.id                        AS "Id",
                   c.licenca_id                AS "LicencaId",
                   c.cliente_final_id          AS "ClienteFinalId",
                   c.cliente_nome              AS "ClienteNome",
                   a.titulo                    AS "AplicativoTitulo",
                   c.tipo                      AS "Tipo",
                   c.periodicidade             AS "Periodicidade",
                   ''                          AS "CicloPorExtenso",
                   c.tipo_contagem             AS "TipoContagem",
                   c.quantidade_contratada     AS "QuantidadeContratada",
                   c.preco_unitario_centavos   AS "PrecoUnitarioCentavos",
                   c.desconto_percentual       AS "DescontoPercentual",
                   c.valor_periodo_centavos    AS "ValorPeriodoCentavos",
                   0::bigint                   AS "EquivalenteMensalCentavos",
                   c.data_inicio::timestamp    AS "DataInicio",
                   c.dia_vencimento            AS "DiaVencimento",
                   c.periodo_teste_dias        AS "PeriodoTesteDias",
                   c.numero_parcelas           AS "NumeroParcelas",
                   c.status                    AS "Status",
                   c.criado_em                 AS "CriadoEm",
                   (SELECT MIN(t.vencimento)::timestamp FROM titulo t
                     WHERE t.contrato_id = c.id
                       AND t.status = 'aberto') AS "ProximoVencimento"
            FROM contrato c
            LEFT JOIN licenca l   ON l.id = c.licenca_id
            LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
            WHERE c.id_cliente = @IdCliente
              AND (@Status IS NULL OR c.status = @Status)
              AND (@ClienteFinal IS NULL OR c.cliente_nome ILIKE '%' || @ClienteFinal || '%')
              AND (@Periodicidade IS NULL OR c.periodicidade = @Periodicidade)
            ORDER BY c.criado_em DESC
            LIMIT @Limite OFFSET @Offset
            """;
        var param = new
        {
            IdCliente = idCliente, Status = status, ClienteFinal = clienteFinal,
            Periodicidade = periodicidade,
            Limite = tamanhoPagina, Offset = (pagina - 1) * tamanhoPagina,
        };
        using var conn = _factory.CreateConnection();
        var total = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition(sqlCount, param, cancellationToken: ct));
        var itens = (await conn.QueryAsync<ContratoResult>(
            new CommandDefinition(sqlItens, param, cancellationToken: ct))).AsList();

        itens = itens.Select(Enriquecer).ToList();
        return new PagedResult<ContratoResult>(itens, total, pagina, tamanhoPagina);
    }

    public async Task<ContratoDetalheResult?> BuscarPorIdAsync(
        Guid idCliente, Guid id, CancellationToken ct = default)
    {
        const string sql = """
            SELECT c.id                        AS "Id",
                   c.licenca_id                AS "LicencaId",
                   c.cliente_final_id          AS "ClienteFinalId",
                   c.cliente_nome              AS "ClienteNome",
                   c.cliente_documento         AS "ClienteDocumento",
                   c.cliente_contato           AS "ClienteContato",
                   a.titulo                    AS "AplicativoTitulo",
                   l.ativo                     AS "LicencaAtivo",
                   lp.data_fim                 AS "LicencaVigenciaFim",
                   c.tipo                      AS "Tipo",
                   c.periodicidade             AS "Periodicidade",
                   ''                          AS "CicloPorExtenso",
                   c.tipo_contagem             AS "TipoContagem",
                   c.quantidade_contratada     AS "QuantidadeContratada",
                   c.preco_unitario_centavos   AS "PrecoUnitarioCentavos",
                   c.desconto_percentual       AS "DescontoPercentual",
                   c.valor_periodo_centavos    AS "ValorPeriodoCentavos",
                   0::bigint                   AS "EquivalenteMensalCentavos",
                   c.data_inicio::timestamp    AS "DataInicio",
                   c.dia_vencimento            AS "DiaVencimento",
                   c.periodo_teste_dias        AS "PeriodoTesteDias",
                   c.numero_parcelas           AS "NumeroParcelas",
                   c.gerar_primeiro_titulo_automatico AS "GerarPrimeiroTituloAutomatico",
                   c.politica_pos_quitacao     AS "PoliticaPosQuitacao",
                   c.regra_ampliacao           AS "RegraAmpliacao",
                   c.regra_transferencia       AS "RegraTransferencia",
                   c.politica_devolucao        AS "PoliticaDevolucao",
                   c.referencia_fiscal         AS "ReferenciaFiscal",
                   c.status                    AS "Status",
                   cr.dias_carencia            AS "ReguaDiasCarencia",
                   cr.dias_ate_restrito        AS "ReguaDiasAteRestrito",
                   cr.dias_ate_suspensao       AS "ReguaDiasAteSuspensao",
                   cr.prazo_x_dias             AS "ReguaPrazoXDias",
                   c.criado_em                 AS "CriadoEm",
                   (c.tipo = 'compra_unica' AND (
                       (SELECT COUNT(*) FROM titulo t
                         WHERE t.contrato_id = c.id
                           AND t.tipo = 'parcela_compra_unica')
                           < COALESCE(c.numero_parcelas, 1)
                       OR EXISTS (SELECT 1 FROM titulo t
                                  WHERE t.contrato_id = c.id
                                    AND t.status IN ('aberto', 'cancelado'))
                       OR NOT EXISTS (SELECT 1 FROM titulo t
                                      WHERE t.contrato_id = c.id
                                        AND t.status = 'baixado')
                   ))                          AS "LicencaProvisoria",
                   c.quantidade_pendente       AS "QuantidadePendente",
                   c.modo_aplicacao_estagios   AS "ModoAplicacaoEstagios",
                   c.adiar_efeito_fim_semana   AS "AdiarEfeitoFimSemana",
                   cr.dias_ate_cancelamento    AS "ReguaDiasAteCancelamento",
                   cr.multa_percentual         AS "ReguaMultaPercentual",
                   cr.juros_mensal_percentual  AS "ReguaJurosMensalPercentual",
                   (SELECT ce.devolucao_proporcional_centavos
                    FROM confirmacao_estagio ce
                    WHERE ce.contrato_id = c.id AND ce.estagio = 5
                    ORDER BY ce.confirmado_em DESC
                    LIMIT 1)                   AS "DevolucaoProporcionalCentavos",
                   c.antecedencia_geracao_dias AS "AntecedenciaGeracaoDias",
                   c.periodicidade_pendente    AS "PeriodicidadePendente",
                   c.preco_unitario_pendente_centavos
                                               AS "PrecoUnitarioPendenteCentavos",
                   c.desconto_pendente_percentual
                                               AS "DescontoPendentePercentual",
                   c.inicio_ciclo_atual::timestamp
                                               AS "InicioCicloAtual"
            FROM contrato c
            LEFT JOIN licenca l        ON l.id = c.licenca_id
            LEFT JOIN aplicacao a      ON a.id = l.id_aplicativo
            LEFT JOIN licenca_periodo lp ON lp.licenca_id = l.id
            LEFT JOIN LATERAL (
                SELECT dias_carencia, dias_ate_restrito,
                       dias_ate_suspensao, prazo_x_dias,
                       dias_ate_cancelamento, multa_percentual,
                       juros_mensal_percentual
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            WHERE c.id = @Id AND c.id_cliente = @IdCliente
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        var detalhe = await conn.QueryFirstOrDefaultAsync<ContratoDetalheResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, Id = id }, cancellationToken: ct));
        return detalhe is null ? null : Enriquecer(detalhe);
    }

    public async Task<IReadOnlyList<EventoTrilhaResult>> ListarTrilhaAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT e.id          AS "Id",
                   e.tipo_evento AS "TipoEvento",
                   e.descricao   AS "Descricao",
                   e.ator        AS "Ator",
                   e.criado_em   AS "CriadoEm"
            FROM evento_trilha e
            JOIN contrato c ON c.id = e.contrato_id
            WHERE e.contrato_id = @ContratoId
              AND c.id_cliente = @IdCliente
            ORDER BY e.criado_em, e.id
            """;
        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<EventoTrilhaResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, ContratoId = contratoId },
                cancellationToken: ct));
        return itens.AsList();
    }

    public async Task InserirContratoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Contrato contrato,
        string modoAplicacaoEstagios = "manual",
        bool adiarEfeitoFimSemana = false,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO contrato
                (id, id_cliente, cliente_final_id, cliente_nome,
                 cliente_documento, cliente_contato, licenca_id, tipo,
                 periodicidade, tipo_contagem, quantidade_contratada,
                 preco_unitario_centavos, desconto_percentual,
                 valor_periodo_centavos, data_inicio, dia_vencimento,
                 periodo_teste_dias, numero_parcelas,
                 gerar_primeiro_titulo_automatico, politica_pos_quitacao,
                 regra_ampliacao, regra_transferencia, politica_devolucao,
                 referencia_fiscal, status, criado_em,
                 modo_aplicacao_estagios, adiar_efeito_fim_semana,
                 antecedencia_geracao_dias)
            VALUES
                (@Id, @IdCliente, @ClienteFinalId, @ClienteNome,
                 @ClienteDocumento, @ClienteContato, @LicencaId, @Tipo,
                 @Periodicidade, @TipoContagem, @QuantidadeContratada,
                 @PrecoUnitarioCentavos, @DescontoPercentual,
                 @ValorPeriodoCentavos, @DataInicio, @DiaVencimento,
                 @PeriodoTesteDias, @NumeroParcelas,
                 @GerarPrimeiroTituloAutomatico, @PoliticaPosQuitacao,
                 @RegraAmpliacao, @RegraTransferencia, @PoliticaDevolucao,
                 @ReferenciaFiscal, @Status, @CriadoEm,
                 @ModoAplicacaoEstagios, @AdiarEfeitoFimSemana,
                 @AntecedenciaGeracaoDias)
            """;
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(sql,
                new
                {
                    contrato.Id, contrato.IdCliente,
                    contrato.ClienteFinalId, contrato.ClienteNome,
                    contrato.ClienteDocumento, contrato.ClienteContato,
                    contrato.LicencaId, contrato.Tipo,
                    contrato.Periodicidade, contrato.TipoContagem,
                    contrato.QuantidadeContratada,
                    contrato.PrecoUnitarioCentavos,
                    contrato.DescontoPercentual,
                    contrato.ValorPeriodoCentavos, contrato.DataInicio,
                    contrato.DiaVencimento, contrato.PeriodoTesteDias,
                    contrato.NumeroParcelas,
                    contrato.GerarPrimeiroTituloAutomatico,
                    contrato.PoliticaPosQuitacao, contrato.RegraAmpliacao,
                    contrato.RegraTransferencia,
                    contrato.PoliticaDevolucao, contrato.ReferenciaFiscal,
                    contrato.Status, contrato.CriadoEm,
                    ModoAplicacaoEstagios = modoAplicacaoEstagios,
                    AdiarEfeitoFimSemana = adiarEfeitoFimSemana,
                    contrato.AntecedenciaGeracaoDias,
                },
                transaction: transaction, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            // Índice único de licenca_id (D1): corrida entre cadastros.
            throw new LicencaJaVinculadaException();
        }
    }

    public async Task InserirConfiguracaoReguaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid idCliente, string? periodicidade,
        int diasCarencia, int diasAteRestrito, int diasAteSuspensao,
        int prazoXDias,
        int diasAteCancelamento = 90,
        decimal multaPercentual = 2,
        decimal jurosMensalPercentual = 1,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO configuracao_regua
                (contrato_id, id_cliente, periodicidade, dias_carencia,
                 dias_ate_restrito, dias_ate_suspensao, prazo_x_dias,
                 vigencia_inicio, dias_ate_cancelamento,
                 multa_percentual, juros_mensal_percentual)
            VALUES
                (@ContratoId, @IdCliente, @Periodicidade, @DiasCarencia,
                 @DiasAteRestrito, @DiasAteSuspensao, @PrazoXDias,
                 CURRENT_DATE, @DiasAteCancelamento,
                 @MultaPercentual, @JurosMensalPercentual)
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId, IdCliente = idCliente,
                Periodicidade = periodicidade, DiasCarencia = diasCarencia,
                DiasAteRestrito = diasAteRestrito,
                DiasAteSuspensao = diasAteSuspensao, PrazoXDias = prazoXDias,
                DiasAteCancelamento = diasAteCancelamento,
                MultaPercentual = multaPercentual,
                JurosMensalPercentual = jurosMensalPercentual,
            },
            transaction: transaction, cancellationToken: ct));
    }

    /// <summary>
    /// Confirmação do estágio duro aplicado (tarefa 2.6, E1/E2),
    /// na transação da trilha. Devolução proporcional só no
    /// cancelamento confirmado (E5).
    /// </summary>
    public async Task<Guid> InserirConfirmacaoEstagioAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, int estagio, Guid? confirmadoPorUsuarioId,
        string motivo, long? devolucaoProporcionalCentavos,
        string origem = "vendedor", Guid? tituloId = null,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO confirmacao_estagio
                (contrato_id, estagio, confirmado_por_usuario_id,
                 motivo, devolucao_proporcional_centavos,
                 origem, titulo_id)
            VALUES
                (@ContratoId, @Estagio, @ConfirmadoPorUsuarioId,
                 @Motivo, @DevolucaoProporcionalCentavos,
                 @Origem, @TituloId)
            RETURNING id
            """;
        return await connection.QuerySingleAsync<Guid>(
            new CommandDefinition(sql,
                new
                {
                    ContratoId = contratoId, Estagio = estagio,
                    ConfirmadoPorUsuarioId = confirmadoPorUsuarioId,
                    Motivo = motivo,
                    DevolucaoProporcionalCentavos =
                        devolucaoProporcionalCentavos,
                    Origem = origem,
                    TituloId = tituloId,
                },
                transaction: transaction, cancellationToken: ct));
    }

    /// <summary>
    /// Encerra a confirmação ativa (reversão do administrador,
    /// substituição por estágio maior ou baixa que tira o
    /// atraso — tarefa 2.6). Devolve o estágio encerrado.
    /// </summary>
    public async Task<int?> EncerrarConfirmacaoAtivaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string motivoEncerramento,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE confirmacao_estagio
            SET encerrado_em = now(),
                encerrado_motivo = @MotivoEncerramento
            WHERE contrato_id = @ContratoId AND encerrado_em IS NULL
            RETURNING estagio
            """;
        return await connection.QueryFirstOrDefaultAsync<int?>(
            new CommandDefinition(sql,
                new
                {
                    ContratoId = contratoId,
                    MotivoEncerramento = motivoEncerramento,
                },
                transaction: transaction, cancellationToken: ct));
    }

    public Task InserirEventoTrilhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default)
        => InserirEventoTrilhaAsync(
            connection, transaction, contratoId, tipoEvento,
            descricao, atorUsuarioId, dadosDepoisJson, "vendedor", ct);

    /// <summary>
    /// Evento de trilha com ator explícito: "sistema" na
    /// geração automática da Fase 3 (origem automática na
    /// trilha), "vendedor" no manual.
    /// </summary>
    public async Task InserirEventoTrilhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson, string ator,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO evento_trilha
                (contrato_id, tipo_evento, descricao, ator,
                 ator_usuario_id, dados_depois)
            VALUES
                (@ContratoId, @TipoEvento, @Descricao, @Ator,
                 @AtorUsuarioId, @DadosDepois::jsonb)
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId, TipoEvento = tipoEvento,
                Descricao = descricao, Ator = ator,
                AtorUsuarioId = atorUsuarioId,
                DadosDepois = dadosDepoisJson,
            },
            transaction: transaction, cancellationToken: ct));
    }

    // -----------------------------------------------------------------
    // Títulos (tarefa 1.3; encargos na 2.2). Situação exibida
    // calculada da data: aberto + vencimento >= hoje = a_vencer;
    // aberto + vencido = vencido. Saldo = valor - principal
    // abatido (estorno desfaz a decomposição e reabre o saldo);
    // multa/juros abertos são calculados na leitura (E3).
    // -----------------------------------------------------------------
    // Linha crua do título + percentuais vigentes do contrato;
    // a composição de encargos (E3) é calculada na leitura pela
    // função pura de domínio, dos lançamentos do título.
    private static readonly string SqlTitulo = """
        SELECT t.id                        AS "Id",
               t.contrato_id               AS "ContratoId",
               c.cliente_nome              AS "ClienteNome",
               a.titulo                    AS "AplicativoTitulo",
               t.numero                    AS "Numero",
               t.tipo                      AS "Tipo",
               t.valor_centavos            AS "ValorCentavos",
               (t.valor_centavos -
        """ + "\n" + SqlPrincipalAbatido + "\n" + """
               )::bigint                   AS "SaldoCentavos",
               t.vencimento::timestamp     AS "Vencimento",
               t.periodo_inicio::timestamp AS "PeriodoInicio",
               t.periodo_fim::timestamp    AS "PeriodoFim",
               t.status                    AS "Status",
               CASE WHEN t.status <> 'aberto' THEN t.status
                    WHEN t.vencimento < CURRENT_DATE THEN 'vencido'
                    ELSE 'a_vencer'
               END                         AS "SituacaoExibida",
               t.quantidade_fotografada    AS "QuantidadeFotografada",
               t.preco_unitario_centavos   AS "PrecoUnitarioCentavos",
               t.meses_fotografados        AS "MesesFotografados",
               t.desconto_percentual       AS "DescontoPercentual",
               t.criado_em                 AS "CriadoEm",
               t.titulo_origem_id          AS "TituloOrigemId",
               COALESCE(cr.multa_percentual, 0)
                                           AS "MultaPercentual",
               COALESCE(cr.juros_mensal_percentual, 0)
                                           AS "JurosMensalPercentual",
               fat.id                      AS "FaturaId",
               fat.numero                  AS "FaturaNumero",
        """ + "\n" + "               CASE WHEN fat.id IS NULL THEN NULL ELSE "
            + SqlStatusFatura("fat") + " END AS \"FaturaStatus\"\n"
            + """
        FROM titulo t
        JOIN contrato c ON c.id = t.contrato_id
        LEFT JOIN fatura fat ON fat.titulo_id = t.id
        LEFT JOIN licenca l   ON l.id = c.licenca_id
        LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
        LEFT JOIN LATERAL (
            SELECT multa_percentual, juros_mensal_percentual
            FROM configuracao_regua
            WHERE contrato_id = c.id
              AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
            ORDER BY vigencia_inicio DESC, criado_em DESC
            LIMIT 1
        ) cr ON TRUE
        """;

    // Público porque o Dapper materializa por reflexão de outro
    // assembly — tipo privado aninhado não é acessível a ele.
    public sealed record LinhaTitulo(
        Guid Id,
        Guid ContratoId,
        string ClienteNome,
        string? AplicativoTitulo,
        int Numero,
        string Tipo,
        long ValorCentavos,
        long SaldoCentavos,
        DateTime Vencimento,
        DateTime? PeriodoInicio,
        DateTime? PeriodoFim,
        string Status,
        string SituacaoExibida,
        int? QuantidadeFotografada,
        long? PrecoUnitarioCentavos,
        int? MesesFotografados,
        decimal? DescontoPercentual,
        DateTime CriadoEm,
        Guid? TituloOrigemId,
        decimal MultaPercentual,
        decimal JurosMensalPercentual,
        Guid? FaturaId,
        string? FaturaNumero,
        string? FaturaStatus);

    // Composição aberta de encargos (tarefa 2.2, decisão E3)
    // recalculada no dia da consulta, com a data de referência
    // em America/Sao_Paulo (E7). Título fechado não acumula
    // encargo: o dele é o que a decomposição das baixas
    // registrou no fechamento.
    private static async Task<List<TituloResult>> EnriquecerTitulosAsync(
        System.Data.IDbConnection conn, List<LinhaTitulo> linhas,
        CancellationToken ct)
    {
        var lancamentos = await ObterLancamentosAsync(
            conn, linhas.Select(l => l.Id).ToArray(), ct);
        var referencia = ReguaInadimplencia.DataReferencia(
            DateTimeOffset.UtcNow);
        return linhas.Select(linha =>
        {
            var composicao = linha.Status == "aberto"
                ? EncargosAtraso.Calcular(
                    linha.ValorCentavos, linha.Vencimento, referencia,
                    new ConfiguracaoEncargos(
                        linha.MultaPercentual,
                        linha.JurosMensalPercentual),
                    LancamentosDe(lancamentos, linha.Id))
                : new ComposicaoDevido(linha.SaldoCentavos, 0, 0, 0);
            return new TituloResult(
                linha.Id, linha.ContratoId, linha.ClienteNome,
                linha.AplicativoTitulo, linha.Numero, linha.Tipo,
                linha.ValorCentavos, composicao.SaldoPrincipalCentavos,
                linha.Vencimento, linha.PeriodoInicio, linha.PeriodoFim,
                linha.Status, linha.SituacaoExibida,
                linha.QuantidadeFotografada, linha.PrecoUnitarioCentavos,
                linha.MesesFotografados, linha.DescontoPercentual,
                linha.CriadoEm,
                composicao.DiasAtraso, composicao.MultaCentavos,
                composicao.JurosCentavos,
                composicao.TotalDevidoCentavos,
                linha.TituloOrigemId,
                linha.FaturaId, linha.FaturaNumero,
                linha.FaturaStatus);
        }).ToList();
    }

    private const string SqlFiltroSituacao = """
        (@Situacao IS NULL
         OR (@Situacao = 'aberto' AND t.status = 'aberto')
         OR (@Situacao = 'a_vencer' AND t.status = 'aberto'
             AND t.vencimento >= CURRENT_DATE)
         OR (@Situacao = 'vencido' AND t.status = 'aberto'
             AND t.vencimento < CURRENT_DATE)
         OR (@Situacao IN ('baixado', 'cancelado', 'renegociado')
             AND t.status = @Situacao))
        """;

    public async Task<PagedResult<TituloResult>> ListarTitulosAsync(
        Guid idCliente, string? situacao, string? clienteFinal,
        Guid? contratoId, int pagina, int tamanhoPagina,
        DateTime? vencimentoDe = null, DateTime? vencimentoAte = null,
        CancellationToken ct = default)
    {
        // Concatenação de fragmentos SQL sempre com separador
        // explícito: raw string come a quebra de linha das pontas
        // (foi o bug "l.idWHERE" da PR #313).
        // Filtro de vencimento só entra no SQL quando informado:
        // parâmetro DateTime nulo com cast é inferência frágil no
        // Postgres/Npgsql, e cláusula ausente é filtro ausente.
        var filtroVencimento = string.Empty;
        if (vencimentoDe is not null)
            filtroVencimento += "  AND t.vencimento >= @VencimentoDe::date\n";
        if (vencimentoAte is not null)
            filtroVencimento += "  AND t.vencimento <= @VencimentoAte::date\n";
        var sqlCount = "SELECT COUNT(*) FROM titulo t\n"
            + "JOIN contrato c ON c.id = t.contrato_id\n"
            + "WHERE c.id_cliente = @IdCliente\n"
            + "  AND " + SqlFiltroSituacao + "\n"
            + "  AND (@ClienteFinal IS NULL"
            + " OR c.cliente_nome ILIKE '%' || @ClienteFinal || '%')\n"
            + "  AND (@ContratoId IS NULL OR t.contrato_id = @ContratoId)\n"
            + filtroVencimento;
        var sqlItens = SqlTitulo + "\n"
            + "WHERE c.id_cliente = @IdCliente\n"
            + "  AND " + SqlFiltroSituacao + "\n"
            + "  AND (@ClienteFinal IS NULL"
            + " OR c.cliente_nome ILIKE '%' || @ClienteFinal || '%')\n"
            + "  AND (@ContratoId IS NULL OR t.contrato_id = @ContratoId)\n"
            + filtroVencimento
            + "ORDER BY t.vencimento, t.numero\n"
            + "LIMIT @Limite OFFSET @Offset";
        var param = new
        {
            IdCliente = idCliente, Situacao = situacao,
            ClienteFinal = clienteFinal, ContratoId = contratoId,
            VencimentoDe = vencimentoDe, VencimentoAte = vencimentoAte,
            Limite = tamanhoPagina, Offset = (pagina - 1) * tamanhoPagina,
        };
        using var conn = _factory.CreateConnection();
        var total = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition(sqlCount, param, cancellationToken: ct));
        var linhas = (await conn.QueryAsync<LinhaTitulo>(
            new CommandDefinition(sqlItens, param, cancellationToken: ct))).AsList();
        var itens = await EnriquecerTitulosAsync(conn, linhas, ct);
        return new PagedResult<TituloResult>(itens, total, pagina, tamanhoPagina);
    }

    public async Task<IReadOnlyList<TituloResult>> ListarTitulosDoContratoAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default)
    {
        var sql = SqlTitulo + "\n"
            + "WHERE c.id_cliente = @IdCliente AND t.contrato_id = @ContratoId\n"
            + "ORDER BY t.numero";
        using var conn = _factory.CreateConnection();
        var linhas = (await conn.QueryAsync<LinhaTitulo>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, ContratoId = contratoId },
                cancellationToken: ct))).AsList();
        return await EnriquecerTitulosAsync(conn, linhas, ct);
    }

    // -----------------------------------------------------------------
    // Resumo do vendedor (tarefa 1.6; encargos na 2.2): previsão
    // simples somando o saldo de PRINCIPAL dos títulos abertos
    // por vencimento — vencidos (< hoje), próximos 30 dias (hoje
    // até hoje+30) e mês seguinte (mês civil seguinte) — com a
    // composição de encargos abertos de cada faixa recalculada
    // no dia (decisão E3), para o resumo falar a mesma conta das
    // telas de título. "Hoje" das faixas é o CURRENT_DATE do
    // banco, o mesmo da situação exibida; os dias de atraso dos
    // encargos usam a data em America/Sao_Paulo (E7), como nas
    // demais telas. Baixado/cancelado não entra; baixa parcial
    // já abateu o principal.
    // -----------------------------------------------------------------
    public async Task<ResumoFinanceiroResult> ObterResumoAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        const string sql = """
            SELECT t.id AS "Id",
                   t.vencimento::timestamp AS "Vencimento",
                   t.valor_centavos AS "ValorCentavos",
                   COALESCE(cr.multa_percentual, 0)
                       AS "MultaPercentual",
                   COALESCE(cr.juros_mensal_percentual, 0)
                       AS "JurosMensalPercentual",
                   CURRENT_DATE::timestamp AS "HojeBanco"
            FROM titulo t
            JOIN contrato c ON c.id = t.contrato_id
            LEFT JOIN LATERAL (
                SELECT multa_percentual, juros_mensal_percentual
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL
                       OR vigencia_fim >= CURRENT_DATE)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            WHERE c.id_cliente = @IdCliente
              AND t.status = 'aberto'
            """;
        using var conn = _factory.CreateConnection();
        var linhas = (await conn.QueryAsync<LinhaResumoTitulo>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente },
                cancellationToken: ct))).AsList();

        var hoje = linhas.Count > 0
            ? linhas[0].HojeBanco.Date
            : await conn.ExecuteScalarAsync<DateTime>(
                new CommandDefinition(
                    "SELECT CURRENT_DATE::timestamp",
                    cancellationToken: ct));
        var referenciaEncargos = ReguaInadimplencia.DataReferencia(
            DateTimeOffset.UtcNow);
        var lancamentos = await ObterLancamentosAsync(
            conn, linhas.Select(l => l.Id).ToArray(), ct);

        var composicoes = linhas.Select(linha => (
            linha.Vencimento,
            Composicao: EncargosAtraso.Calcular(
                linha.ValorCentavos, linha.Vencimento,
                referenciaEncargos,
                new ConfiguracaoEncargos(
                    linha.MultaPercentual, linha.JurosMensalPercentual),
                LancamentosDe(lancamentos, linha.Id))))
            .Where(x => x.Composicao.SaldoPrincipalCentavos > 0)
            .ToList();

        FaixaResumoResult Faixa(
            Func<DateTime, bool> naFaixa,
            DateTime? inicio, DateTime? fim)
        {
            var daFaixa = composicoes
                .Where(x => naFaixa(x.Vencimento.Date)).ToList();
            return new FaixaResumoResult(
                daFaixa.Sum(x => x.Composicao.SaldoPrincipalCentavos),
                daFaixa.Count,
                inicio,
                fim,
                daFaixa.Sum(x => x.Composicao.MultaCentavos),
                daFaixa.Sum(x => x.Composicao.JurosCentavos),
                daFaixa.Sum(x => x.Composicao.TotalDevidoCentavos));
        }

        var inicioMesSeguinte = new DateTime(hoje.Year, hoje.Month, 1)
            .AddMonths(1);
        return new ResumoFinanceiroResult(
            hoje,
            Faixa(v => v < hoje, null, null),
            Faixa(v => v >= hoje && v <= hoje.AddDays(30),
                hoje, hoje.AddDays(30)),
            Faixa(v => v >= inicioMesSeguinte
                       && v < inicioMesSeguinte.AddMonths(1),
                inicioMesSeguinte,
                inicioMesSeguinte.AddMonths(1).AddDays(-1)));
    }

    // Público porque o Dapper materializa por reflexão de outro
    // assembly — tipo privado aninhado não é acessível a ele.
    public sealed record LinhaResumoTitulo(
        Guid Id,
        DateTime Vencimento,
        long ValorCentavos,
        decimal MultaPercentual,
        decimal JurosMensalPercentual,
        DateTime HojeBanco);

    /// <summary>
    /// Dados crus da receita prevista (Fase 5, tarefa
    /// 5.1, decisão H1): contratos de assinatura do
    /// vendedor com prazos vigentes da régua, confirmação
    /// ativa e títulos abertos com saldo (a entrada do
    /// estágio calculado/aplicado que decide quem projeta,
    /// leitura A2 — mesma leitura da tarefa 2.1, sem
    /// inventar prazo para contrato sem régua), títulos
    /// reais com vencimento no horizonte para a coluna já
    /// faturado (aberto ou baixado; cancelado não faturou
    /// e renegociado foi substituído pelos títulos do
    /// acordo) e o crédito pendente dos contratos
    /// (leitura A3, fora do previsto). Tenant-scoped
    /// pelo idCliente em todas as leituras.
    /// </summary>
    public async Task<DadosReceitaPrevistaResult>
        ObterDadosReceitaPrevistaAsync(
            Guid idCliente, DateTime referencia,
            DateTime inicioHorizonte,
            DateTime fimHorizonteExclusivo,
            CancellationToken ct = default)
    {
        const string sqlContratos = """
            SELECT c.id                    AS "ContratoId",
                   c.periodicidade         AS "Periodicidade",
                   c.tipo_contagem         AS "TipoContagem",
                   c.valor_periodo_centavos
                                           AS "ValorPeriodoCentavos",
                   c.data_inicio::timestamp AS "DataInicio",
                   c.dia_vencimento        AS "DiaVencimento",
                   c.periodo_teste_dias    AS "PeriodoTesteDias",
                   c.status                AS "Status",
                   c.modo_aplicacao_estagios
                                           AS "ModoAplicacaoEstagios",
                   c.adiar_efeito_fim_semana
                                           AS "AdiarEfeitoFimSemana",
                   cr.dias_carencia        AS "DiasCarencia",
                   cr.dias_ate_restrito    AS "DiasAteRestrito",
                   cr.dias_ate_suspensao   AS "DiasAteSuspensao",
                   cr.prazo_x_dias         AS "PrazoXDias",
                   cr.dias_ate_cancelamento
                                           AS "DiasAteCancelamento",
                   ce.estagio              AS "EstagioConfirmado",
                   c.quantidade_contratada AS "QuantidadeContratada",
                   c.quantidade_pendente   AS "QuantidadePendente",
                   c.periodicidade_pendente
                                           AS "PeriodicidadePendente",
                   c.preco_unitario_pendente_centavos
                                           AS "PrecoUnitarioPendenteCentavos",
                   c.desconto_pendente_percentual
                                           AS "DescontoPendentePercentual",
                   (SELECT MAX(t.periodo_fim)::timestamp
                    FROM titulo t
                    WHERE t.contrato_id = c.id
                      AND (t.tipo = 'periodo'
                           OR (t.tipo = 'renegociacao'
                               AND t.status <> 'cancelado'))
                      AND t.periodo_fim IS NOT NULL)
                                           AS "CoberturaFim",
                   c.inicio_ciclo_atual::timestamp
                                           AS "InicioCicloAtual",
                   c.periodicidade_anterior
                                           AS "PeriodicidadeAnterior",
                   c.valor_periodo_anterior_centavos
                                           AS "ValorPeriodoAnteriorCentavos",
                   c.inicio_ciclo_anterior::timestamp
                                           AS "InicioCicloAnterior"
            FROM contrato c
            LEFT JOIN LATERAL (
                SELECT dias_carencia, dias_ate_restrito,
                       dias_ate_suspensao, prazo_x_dias,
                       dias_ate_cancelamento
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL
                       OR vigencia_fim >= @Referencia::date)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            LEFT JOIN LATERAL (
                SELECT estagio
                FROM confirmacao_estagio
                WHERE contrato_id = c.id
                  AND encerrado_em IS NULL
                ORDER BY confirmado_em DESC
                LIMIT 1
            ) ce ON TRUE
            WHERE c.id_cliente = @IdCliente
              AND c.tipo = 'assinatura'
            ORDER BY c.criado_em, c.id
            """;
        var sqlTitulosAbertos = """
            SELECT t.contrato_id           AS "ContratoId",
                   t.id                    AS "Id",
                   t.numero                AS "Numero",
                   t.vencimento::timestamp AS "Vencimento",
                   (t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                   )::bigint               AS "SaldoCentavos",
                   t.status                AS "Status"
            FROM titulo t
            JOIN contrato c ON c.id = t.contrato_id
            WHERE c.id_cliente = @IdCliente
              AND c.tipo = 'assinatura'
              AND t.status = 'aberto'
              AND t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                  > 0
            ORDER BY t.vencimento, t.numero
            """;
        const string sqlFaturados = """
            SELECT t.vencimento::timestamp AS "Vencimento",
                   -- A quebra do faturado é a periodicidade
                   -- fotografada no título (meses), não a
                   -- vigente do contrato: depois de uma
                   -- troca aplicada (5.6), título mensal
                   -- antigo continua mensal na quebra.
                   CASE WHEN c.tipo = 'compra_unica'
                             THEN 'compra_unica'
                        WHEN t.meses_fotografados = 3
                             THEN 'trimestral'
                        WHEN t.meses_fotografados = 4
                             THEN 'quadrimestral'
                        WHEN t.meses_fotografados = 6
                             THEN 'semestral'
                        WHEN t.meses_fotografados = 12
                             THEN 'anual'
                        ELSE 'mensal'
                   END                     AS "Periodicidade",
                   c.tipo_contagem         AS "TipoContagem",
                   t.valor_centavos        AS "ValorCentavos"
            FROM titulo t
            JOIN contrato c ON c.id = t.contrato_id
            WHERE c.id_cliente = @IdCliente
              AND t.status IN ('aberto', 'baixado')
              AND t.vencimento >= @InicioHorizonte::date
              AND t.vencimento < @FimHorizonteExclusivo::date
            ORDER BY t.vencimento, t.numero
            """;
        const string sqlCredito = """
            SELECT COALESCE(SUM(
                       valor_centavos
                       - valor_aplicado_centavos), 0)::bigint
            FROM credito_contrato
            WHERE id_cliente = @IdCliente
              AND estado = 'pendente'
            """;

        using var conn = _factory.CreateConnection();
        var linhas = (await conn.QueryAsync<LinhaContratoReceita>(
            new CommandDefinition(sqlContratos,
                new
                {
                    IdCliente = idCliente,
                    Referencia = referencia,
                },
                cancellationToken: ct))).AsList();
        var abertos = (await conn.QueryAsync<LinhaTituloAbertoReceita>(
            new CommandDefinition(sqlTitulosAbertos,
                new { IdCliente = idCliente },
                cancellationToken: ct))).AsList();
        var faturados =
            (await conn.QueryAsync<TituloFaturadoReceitaResult>(
                new CommandDefinition(sqlFaturados,
                    new
                    {
                        IdCliente = idCliente,
                        InicioHorizonte = inicioHorizonte,
                        FimHorizonteExclusivo = fimHorizonteExclusivo,
                    },
                    cancellationToken: ct))).AsList();
        var creditoPendente = await conn.ExecuteScalarAsync<long>(
            new CommandDefinition(sqlCredito,
                new { IdCliente = idCliente },
                cancellationToken: ct));

        var abertosPorContrato = abertos
            .GroupBy(t => t.ContratoId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<TituloAbertoRegua>)g
                    .Select(t => new TituloAbertoRegua(
                        t.Id, t.Numero, t.Vencimento,
                        t.SaldoCentavos, t.Status))
                    .ToList());
        var contratos = linhas
            .Select(linha => new DadosContratoReceitaResult(
                linha.ContratoId,
                linha.Periodicidade,
                linha.TipoContagem,
                linha.ValorPeriodoCentavos,
                linha.DataInicio,
                linha.DiaVencimento,
                linha.PeriodoTesteDias,
                linha.Status,
                linha.ModoAplicacaoEstagios,
                linha.AdiarEfeitoFimSemana,
                linha.DiasCarencia,
                linha.DiasAteRestrito,
                linha.DiasAteSuspensao,
                linha.PrazoXDias,
                linha.DiasAteCancelamento,
                linha.EstagioConfirmado,
                abertosPorContrato.TryGetValue(
                    linha.ContratoId, out var titulos)
                    ? titulos
                    : [],
                linha.QuantidadeContratada,
                linha.QuantidadePendente,
                linha.PeriodicidadePendente,
                linha.PrecoUnitarioPendenteCentavos,
                linha.DescontoPendentePercentual,
                linha.CoberturaFim,
                linha.InicioCicloAtual,
                linha.PeriodicidadeAnterior,
                linha.ValorPeriodoAnteriorCentavos,
                linha.InicioCicloAnterior))
            .ToList();

        return new DadosReceitaPrevistaResult(
            contratos, faturados, creditoPendente);
    }

    // Público porque o Dapper materializa por reflexão
    // de outro assembly — tipo privado aninhado não é
    // acessível a ele. Prazos anuláveis: contrato sem
    // régua gravada não projeta (tarefa 5.1, leitura A2).
    public sealed record LinhaContratoReceita(
        Guid ContratoId,
        string? Periodicidade,
        string TipoContagem,
        long ValorPeriodoCentavos,
        DateTime DataInicio,
        int DiaVencimento,
        int PeriodoTesteDias,
        string Status,
        string ModoAplicacaoEstagios,
        bool AdiarEfeitoFimSemana,
        int? DiasCarencia,
        int? DiasAteRestrito,
        int? DiasAteSuspensao,
        int? PrazoXDias,
        int? DiasAteCancelamento,
        int? EstagioConfirmado,
        int QuantidadeContratada,
        int? QuantidadePendente,
        string? PeriodicidadePendente,
        long? PrecoUnitarioPendenteCentavos,
        decimal? DescontoPendentePercentual,
        DateTime? CoberturaFim,
        DateTime? InicioCicloAtual,
        string? PeriodicidadeAnterior,
        long? ValorPeriodoAnteriorCentavos,
        DateTime? InicioCicloAnterior);

    public sealed record LinhaTituloAbertoReceita(
        Guid ContratoId,
        Guid Id,
        int Numero,
        DateTime Vencimento,
        long SaldoCentavos,
        string Status);

    /// <summary>
    /// Dados crus da carteira vencida (Fase 5, tarefa
    /// 5.2, decisão H4): títulos abertos vencidos antes
    /// da referência, com a composição aberta de encargos
    /// recalculada na leitura (decisão E3) — a mesma
    /// fonte e a mesma conta do total vencido do Resumo
    /// da Fase 1, para o total das faixas fechar com o
    /// dele. Só título com saldo de principal maior que
    /// zero entra: baixado/cancelado não entra, baixa
    /// parcial já abateu, e o renegociado saiu pelo
    /// acordo novo (quem conta é o título do acordo).
    /// Contrato cancelado com saldo vem, marcado pelo
    /// status, como o Resumo também o conta. Os prazos
    /// vigentes da régua, o modo de aplicação, o
    /// adiamento e a confirmação ativa vão junto para o
    /// handler derivar o estágio calculado/aplicado sem
    /// inventar prazo. Tenant-scoped pelo idCliente.
    /// </summary>
    public async Task<DadosCarteiraVencidaResult>
        ObterDadosCarteiraVencidaAsync(
            Guid idCliente, DateTime referencia,
            CancellationToken ct = default)
    {
        const string sql = """
            SELECT t.id                    AS "TituloId",
                   t.contrato_id           AS "ContratoId",
                   c.cliente_nome          AS "ClienteNome",
                   a.titulo                AS "AplicativoTitulo",
                   c.status                AS "StatusContrato",
                   t.numero                AS "Numero",
                   t.valor_centavos        AS "ValorCentavos",
                   t.vencimento::timestamp AS "Vencimento",
                   c.modo_aplicacao_estagios
                                           AS "ModoAplicacaoEstagios",
                   c.adiar_efeito_fim_semana
                                           AS "AdiarEfeitoFimSemana",
                   cr.dias_carencia        AS "DiasCarencia",
                   cr.dias_ate_restrito    AS "DiasAteRestrito",
                   cr.dias_ate_suspensao   AS "DiasAteSuspensao",
                   cr.prazo_x_dias         AS "PrazoXDias",
                   cr.dias_ate_cancelamento
                                           AS "DiasAteCancelamento",
                   COALESCE(cr.multa_percentual, 0)
                                           AS "MultaPercentual",
                   COALESCE(cr.juros_mensal_percentual, 0)
                                           AS "JurosMensalPercentual",
                   ce.estagio              AS "EstagioConfirmado"
            FROM titulo t
            JOIN contrato c ON c.id = t.contrato_id
            LEFT JOIN licenca l   ON l.id = c.licenca_id
            LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
            LEFT JOIN LATERAL (
                SELECT dias_carencia, dias_ate_restrito,
                       dias_ate_suspensao, prazo_x_dias,
                       dias_ate_cancelamento, multa_percentual,
                       juros_mensal_percentual
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL
                       OR vigencia_fim >= @Referencia::date)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            LEFT JOIN LATERAL (
                SELECT estagio
                FROM confirmacao_estagio
                WHERE contrato_id = c.id
                  AND encerrado_em IS NULL
                ORDER BY confirmado_em DESC
                LIMIT 1
            ) ce ON TRUE
            WHERE c.id_cliente = @IdCliente
              AND t.status = 'aberto'
              AND t.vencimento < @Referencia::date
            ORDER BY t.vencimento, t.numero
            """;

        using var conn = _factory.CreateConnection();
        var linhas = (await conn.QueryAsync<LinhaTituloVencidoCarteira>(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    Referencia = referencia,
                },
                cancellationToken: ct))).AsList();
        var lancamentos = await ObterLancamentosAsync(
            conn, linhas.Select(l => l.TituloId).ToArray(), ct);

        var titulos = linhas
            .Select(linha => (
                Linha: linha,
                Composicao: EncargosAtraso.Calcular(
                    linha.ValorCentavos, linha.Vencimento,
                    referencia,
                    new ConfiguracaoEncargos(
                        linha.MultaPercentual,
                        linha.JurosMensalPercentual),
                    LancamentosDe(lancamentos, linha.TituloId))))
            .Where(x => x.Composicao.SaldoPrincipalCentavos > 0)
            .Select(x => new TituloVencidoCarteiraResult(
                x.Linha.TituloId,
                x.Linha.ContratoId,
                x.Linha.ClienteNome,
                x.Linha.AplicativoTitulo,
                x.Linha.StatusContrato,
                x.Linha.Numero,
                x.Linha.Vencimento,
                x.Composicao.SaldoPrincipalCentavos,
                x.Composicao.MultaCentavos,
                x.Composicao.JurosCentavos,
                x.Composicao.TotalDevidoCentavos,
                x.Linha.ModoAplicacaoEstagios,
                x.Linha.AdiarEfeitoFimSemana,
                x.Linha.DiasCarencia,
                x.Linha.DiasAteRestrito,
                x.Linha.DiasAteSuspensao,
                x.Linha.PrazoXDias,
                x.Linha.DiasAteCancelamento,
                x.Linha.EstagioConfirmado))
            .ToList();

        return new DadosCarteiraVencidaResult(titulos);
    }

    // Público porque o Dapper materializa por reflexão de outro
    // assembly — tipo privado aninhado não é acessível a ele.
    // Prazos anuláveis: contrato sem régua gravada não ganha
    // estágio inventado (tarefa 5.2).
    public sealed record LinhaTituloVencidoCarteira(
        Guid TituloId,
        Guid ContratoId,
        string ClienteNome,
        string? AplicativoTitulo,
        string StatusContrato,
        int Numero,
        long ValorCentavos,
        DateTime Vencimento,
        string ModoAplicacaoEstagios,
        bool AdiarEfeitoFimSemana,
        int? DiasCarencia,
        int? DiasAteRestrito,
        int? DiasAteSuspensao,
        int? PrazoXDias,
        int? DiasAteCancelamento,
        decimal MultaPercentual,
        decimal JurosMensalPercentual,
        int? EstagioConfirmado);

    /// <summary>
    /// Dados crus da taxa de recuperação e renovações
    /// (Fase 5, tarefa 5.3, decisões H3 e H6): títulos
    /// da coorte — vencimento dentro do horizonte e já
    /// vencido até a referência, aberto, baixado ou
    /// renegociado; cancelado fica fora, porque não é
    /// cobrança que a régua recupera — com os
    /// lançamentos de baixa/estorno de cada um (a data
    /// em que o saldo de principal zerou sai deles, no
    /// handler) e, nos renegociados, a data em que o
    /// acordo nasceu: o menor criado_em dos títulos do
    /// acordo ligados por titulo_origem_id (decisão
    /// E4), no dia de America/Sao_Paulo (E7). Título do
    /// acordo entra na coorte do vencimento dele, como
    /// qualquer título. Os contratos de assinatura vão
    /// com prazos vigentes da régua, modo de aplicação,
    /// adiamento, confirmação ativa e títulos abertos
    /// com saldo, para o handler listar as renovações
    /// dos próximos 60 dias e marcar o suspenso pelo
    /// estágio aplicado sem inventar prazo.
    /// Tenant-scoped pelo idCliente.
    /// </summary>
    public async Task<DadosTaxaRecuperacaoResult>
        ObterDadosTaxaRecuperacaoAsync(
            Guid idCliente, DateTime referencia,
            DateTime inicioCoorte,
            DateTime fimCoorteExclusivo,
            CancellationToken ct = default)
    {
        const string sqlCoorte = """
            SELECT t.id                    AS "TituloId",
                   t.contrato_id           AS "ContratoId",
                   t.vencimento::timestamp AS "Vencimento",
                   t.valor_centavos        AS "ValorCentavos",
                   t.status                AS "Status",
                   (SELECT MIN(
                        (filho.criado_em
                            AT TIME ZONE 'America/Sao_Paulo')::date)
                    FROM titulo filho
                    WHERE filho.titulo_origem_id = t.id
                   )::timestamp            AS "DataRenegociacao"
            FROM titulo t
            JOIN contrato c ON c.id = t.contrato_id
            WHERE c.id_cliente = @IdCliente
              AND t.status IN ('aberto', 'baixado', 'renegociado')
              AND t.vencimento >= @InicioCoorte::date
              AND t.vencimento < @FimCoorteExclusivo::date
              AND t.vencimento <= @Referencia::date
            ORDER BY t.vencimento, t.numero
            """;
        const string sqlContratos = """
            SELECT c.id                    AS "ContratoId",
                   c.cliente_nome          AS "ClienteNome",
                   a.titulo                AS "AplicativoTitulo",
                   c.periodicidade         AS "Periodicidade",
                   c.valor_periodo_centavos
                                           AS "ValorPeriodoCentavos",
                   c.data_inicio::timestamp AS "DataInicio",
                   c.status                AS "Status",
                   c.modo_aplicacao_estagios
                                           AS "ModoAplicacaoEstagios",
                   c.adiar_efeito_fim_semana
                                           AS "AdiarEfeitoFimSemana",
                   cr.dias_carencia        AS "DiasCarencia",
                   cr.dias_ate_restrito    AS "DiasAteRestrito",
                   cr.dias_ate_suspensao   AS "DiasAteSuspensao",
                   cr.prazo_x_dias         AS "PrazoXDias",
                   cr.dias_ate_cancelamento
                                           AS "DiasAteCancelamento",
                   ce.estagio              AS "EstagioConfirmado",
                   c.quantidade_contratada AS "QuantidadeContratada",
                   c.quantidade_pendente   AS "QuantidadePendente",
                   c.periodicidade_pendente
                                           AS "PeriodicidadePendente",
                   c.preco_unitario_pendente_centavos
                                           AS "PrecoUnitarioPendenteCentavos",
                   c.desconto_pendente_percentual
                                           AS "DescontoPendentePercentual",
                   (SELECT MAX(t.periodo_fim)::timestamp
                    FROM titulo t
                    WHERE t.contrato_id = c.id
                      AND (t.tipo = 'periodo'
                           OR (t.tipo = 'renegociacao'
                               AND t.status <> 'cancelado'))
                      AND t.periodo_fim IS NOT NULL)
                                           AS "CoberturaFim",
                   c.inicio_ciclo_atual::timestamp
                                           AS "InicioCicloAtual"
            FROM contrato c
            LEFT JOIN licenca l   ON l.id = c.licenca_id
            LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
            LEFT JOIN LATERAL (
                SELECT dias_carencia, dias_ate_restrito,
                       dias_ate_suspensao, prazo_x_dias,
                       dias_ate_cancelamento
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL
                       OR vigencia_fim >= @Referencia::date)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            LEFT JOIN LATERAL (
                SELECT estagio
                FROM confirmacao_estagio
                WHERE contrato_id = c.id
                  AND encerrado_em IS NULL
                ORDER BY confirmado_em DESC
                LIMIT 1
            ) ce ON TRUE
            WHERE c.id_cliente = @IdCliente
              AND c.tipo = 'assinatura'
            ORDER BY c.criado_em, c.id
            """;
        var sqlTitulosAbertos = """
            SELECT t.contrato_id           AS "ContratoId",
                   t.id                    AS "Id",
                   t.numero                AS "Numero",
                   t.vencimento::timestamp AS "Vencimento",
                   (t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                   )::bigint               AS "SaldoCentavos",
                   t.status                AS "Status"
            FROM titulo t
            JOIN contrato c ON c.id = t.contrato_id
            WHERE c.id_cliente = @IdCliente
              AND c.tipo = 'assinatura'
              AND t.status = 'aberto'
              AND t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                  > 0
            ORDER BY t.vencimento, t.numero
            """;

        using var conn = _factory.CreateConnection();
        var linhasCoorte =
            (await conn.QueryAsync<LinhaTituloCoorteTaxa>(
                new CommandDefinition(sqlCoorte,
                    new
                    {
                        IdCliente = idCliente,
                        Referencia = referencia,
                        InicioCoorte = inicioCoorte,
                        FimCoorteExclusivo = fimCoorteExclusivo,
                    },
                    cancellationToken: ct))).AsList();
        var lancamentos = await ObterLancamentosAsync(
            conn, linhasCoorte.Select(l => l.TituloId).ToArray(), ct);
        var linhasContratos =
            (await conn.QueryAsync<LinhaContratoRenovacao>(
                new CommandDefinition(sqlContratos,
                    new
                    {
                        IdCliente = idCliente,
                        Referencia = referencia,
                    },
                    cancellationToken: ct))).AsList();
        var abertos = (await conn.QueryAsync<LinhaTituloAbertoReceita>(
            new CommandDefinition(sqlTitulosAbertos,
                new { IdCliente = idCliente },
                cancellationToken: ct))).AsList();

        var titulos = linhasCoorte
            .Select(linha => new TituloCoorteTaxaResult(
                linha.TituloId,
                linha.ContratoId,
                linha.Vencimento,
                linha.ValorCentavos,
                linha.Status,
                linha.DataRenegociacao,
                LancamentosDe(lancamentos, linha.TituloId)))
            .ToList();

        var abertosPorContrato = abertos
            .GroupBy(t => t.ContratoId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<TituloAbertoRegua>)g
                    .Select(t => new TituloAbertoRegua(
                        t.Id, t.Numero, t.Vencimento,
                        t.SaldoCentavos, t.Status))
                    .ToList());
        var contratos = linhasContratos
            .Select(linha => new DadosContratoRenovacaoResult(
                linha.ContratoId,
                linha.ClienteNome,
                linha.AplicativoTitulo,
                linha.Periodicidade,
                linha.ValorPeriodoCentavos,
                linha.DataInicio,
                linha.Status,
                linha.ModoAplicacaoEstagios,
                linha.AdiarEfeitoFimSemana,
                linha.DiasCarencia,
                linha.DiasAteRestrito,
                linha.DiasAteSuspensao,
                linha.PrazoXDias,
                linha.DiasAteCancelamento,
                linha.EstagioConfirmado,
                abertosPorContrato.TryGetValue(
                    linha.ContratoId, out var titulosAbertos)
                    ? titulosAbertos
                    : [],
                linha.QuantidadeContratada,
                linha.QuantidadePendente,
                linha.PeriodicidadePendente,
                linha.PrecoUnitarioPendenteCentavos,
                linha.DescontoPendentePercentual,
                linha.CoberturaFim,
                linha.InicioCicloAtual))
            .ToList();

        return new DadosTaxaRecuperacaoResult(titulos, contratos);
    }

    // Público porque o Dapper materializa por reflexão
    // de outro assembly — tipo privado aninhado não é
    // acessível a ele. DataRenegociacao nula fora do
    // renegociado; prazos anuláveis: contrato sem régua
    // gravada não ganha estágio inventado (tarefa 5.3).
    public sealed record LinhaTituloCoorteTaxa(
        Guid TituloId,
        Guid ContratoId,
        DateTime Vencimento,
        long ValorCentavos,
        string Status,
        DateTime? DataRenegociacao);

    public sealed record LinhaContratoRenovacao(
        Guid ContratoId,
        string ClienteNome,
        string? AplicativoTitulo,
        string? Periodicidade,
        long ValorPeriodoCentavos,
        DateTime DataInicio,
        string Status,
        string ModoAplicacaoEstagios,
        bool AdiarEfeitoFimSemana,
        int? DiasCarencia,
        int? DiasAteRestrito,
        int? DiasAteSuspensao,
        int? PrazoXDias,
        int? DiasAteCancelamento,
        int? EstagioConfirmado,
        int QuantidadeContratada,
        int? QuantidadePendente,
        string? PeriodicidadePendente,
        long? PrecoUnitarioPendenteCentavos,
        decimal? DescontoPendentePercentual,
        DateTime? CoberturaFim,
        DateTime? InicioCicloAtual);

    public async Task InserirTituloAsync(
        IDbConnection connection, IDbTransaction transaction,
        Titulo titulo, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO titulo
                (id, contrato_id, numero, tipo, valor_centavos,
                 vencimento, status, periodo_inicio, periodo_fim,
                 quantidade_fotografada, preco_unitario_centavos,
                 meses_fotografados, desconto_percentual, criado_em,
                 titulo_origem_id)
            VALUES
                (@Id, @ContratoId, @Numero, @Tipo, @ValorCentavos,
                 @Vencimento, @Status, @PeriodoInicio, @PeriodoFim,
                 @QuantidadeFotografada, @PrecoUnitarioCentavos,
                 @MesesFotografados, @DescontoPercentual, @CriadoEm,
                 @TituloOrigemId)
            """;
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(sql, titulo,
                transaction: transaction, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.SqlState == "23505")
        {
            // Unicidade (contrato, período) / (contrato, tipo,
            // número): clique duplo não duplica título (D3).
            throw new TituloJaGeradoException();
        }
    }

    public Task InserirEventoTrilhaTituloAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid tituloId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default)
        => InserirEventoTrilhaTituloAsync(
            connection, transaction, contratoId, tituloId, tipoEvento,
            descricao, atorUsuarioId, dadosDepoisJson, "vendedor", ct);

    /// <summary>
    /// Evento de trilha do título com ator explícito:
    /// "sistema" no titulo_gerado automático da Fase 3.
    /// </summary>
    public async Task InserirEventoTrilhaTituloAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid tituloId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson, string ator,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO evento_trilha
                (contrato_id, titulo_id, tipo_evento, descricao, ator,
                 ator_usuario_id, dados_depois)
            VALUES
                (@ContratoId, @TituloId, @TipoEvento, @Descricao, @Ator,
                 @AtorUsuarioId, @DadosDepois::jsonb)
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId, TituloId = tituloId,
                TipoEvento = tipoEvento, Descricao = descricao,
                Ator = ator, AtorUsuarioId = atorUsuarioId,
                DadosDepois = dadosDepoisJson,
            },
            transaction: transaction, cancellationToken: ct));
    }

    // -----------------------------------------------------------------
    // Baixas e estorno (tarefa 1.4, decisão D5). Baixa imutável;
    // correção é lançamento de estorno. A trigger da V012 mantém o
    // status do título e rejeita excesso — aqui a rejeição vira
    // BaixaRejeitadaException para o handler responder limpo.
    // -----------------------------------------------------------------
    private const string SqlBaixa = """
        SELECT b.id                  AS "Id",
               b.titulo_id           AS "TituloId",
               t.contrato_id         AS "ContratoId",
               b.tipo                AS "Tipo",
               b.valor_centavos      AS "ValorCentavos",
               b.data_baixa::timestamp AS "DataBaixa",
               b.forma_recebimento   AS "FormaRecebimento",
               b.origem              AS "Origem",
               b.observacao          AS "Observacao",
               b.registrado_por      AS "RegistradoPor",
               b.estorno_de_id       AS "EstornoDeId",
               b.criado_em           AS "CriadoEm",
               b.valor_juros_centavos     AS "ValorJurosCentavos",
               b.valor_multa_centavos     AS "ValorMultaCentavos",
               b.valor_principal_centavos AS "ValorPrincipalCentavos",
               b.id_transacao_provedor    AS "IdTransacaoProvedor",
               b.diferenca_tolerancia_centavos
                   AS "DiferencaToleranciaCentavos"
        FROM baixa b
        JOIN titulo t   ON t.id = b.titulo_id
        JOIN contrato c ON c.id = t.contrato_id
        """;

    public async Task<TituloResult?> BuscarTituloDoVendedorAsync(
        Guid idCliente, Guid tituloId, CancellationToken ct = default)
    {
        var sql = SqlTitulo + "\n"
            + "WHERE c.id_cliente = @IdCliente AND t.id = @TituloId\n"
            + "LIMIT 1";
        using var conn = _factory.CreateConnection();
        var linha = await conn.QueryFirstOrDefaultAsync<LinhaTitulo>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, TituloId = tituloId },
                cancellationToken: ct));
        if (linha is null)
            return null;
        var itens = await EnriquecerTitulosAsync(conn, [linha], ct);
        return itens[0];
    }

    public async Task<BaixaResult?> BuscarBaixaDoVendedorAsync(
        Guid idCliente, Guid baixaId, CancellationToken ct = default)
    {
        var sql = SqlBaixa + "\n"
            + "WHERE c.id_cliente = @IdCliente AND b.id = @BaixaId\n"
            + "LIMIT 1";
        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<BaixaResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, BaixaId = baixaId },
                cancellationToken: ct));
    }

    public async Task<IReadOnlyList<BaixaResult>> ListarBaixasDoTituloAsync(
        Guid idCliente, Guid tituloId, CancellationToken ct = default)
    {
        var sql = SqlBaixa + "\n"
            + "WHERE c.id_cliente = @IdCliente AND b.titulo_id = @TituloId\n"
            + "ORDER BY b.criado_em, b.id";
        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<BaixaResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, TituloId = tituloId },
                cancellationToken: ct));
        return itens.AsList();
    }

    public async Task<DadosEncargosTituloResult?> ObterDadosEncargosTituloAsync(
        Guid idCliente, Guid tituloId, CancellationToken ct = default)
    {
        const string sql = """
            SELECT t.id AS "TituloId",
                   t.contrato_id AS "ContratoId",
                   t.numero AS "Numero",
                   t.valor_centavos AS "ValorCentavos",
                   t.vencimento::timestamp AS "Vencimento",
                   t.status AS "Status",
                   COALESCE(cr.multa_percentual, 0)
                       AS "MultaPercentual",
                   COALESCE(cr.juros_mensal_percentual, 0)
                       AS "JurosMensalPercentual"
            FROM titulo t
            JOIN contrato c ON c.id = t.contrato_id
            LEFT JOIN LATERAL (
                SELECT multa_percentual, juros_mensal_percentual
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL
                       OR vigencia_fim >= CURRENT_DATE)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            WHERE c.id_cliente = @IdCliente AND t.id = @TituloId
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        var linha = await conn.QueryFirstOrDefaultAsync<LinhaDadosEncargos>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, TituloId = tituloId },
                cancellationToken: ct));
        if (linha is null)
            return null;
        var lancamentos = await ObterLancamentosAsync(
            conn, [tituloId], ct);
        return new DadosEncargosTituloResult(
            linha.TituloId, linha.ContratoId, linha.Numero,
            linha.ValorCentavos, linha.Vencimento, linha.Status,
            linha.MultaPercentual, linha.JurosMensalPercentual,
            LancamentosDe(lancamentos, tituloId));
    }

    // Público porque o Dapper materializa por reflexão de outro
    // assembly — tipo privado aninhado não é acessível a ele.
    public sealed record LinhaDadosEncargos(
        Guid TituloId,
        Guid ContratoId,
        int Numero,
        long ValorCentavos,
        DateTime Vencimento,
        string Status,
        decimal MultaPercentual,
        decimal JurosMensalPercentual);

    public Task<Guid> InserirBaixaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string tipo, long valorCentavos,
        DateTime dataBaixa, string? formaRecebimento, string origem,
        string? observacao, Guid? registradoPor, Guid? estornoDeId,
        long? valorJurosCentavos, long? valorMultaCentavos,
        long? valorPrincipalCentavos,
        CancellationToken ct = default)
        => InserirBaixaAsync(
            connection, transaction, tituloId, tipo,
            valorCentavos, dataBaixa, formaRecebimento,
            origem, observacao, registradoPor, estornoDeId,
            valorJurosCentavos, valorMultaCentavos,
            valorPrincipalCentavos,
            idTransacaoProvedor: null,
            diferencaToleranciaCentavos: 0, ct);

    /// <summary>
    /// Lançamento com transação do provedor e diferença
    /// de tolerância absorvida (Fase 4, tarefa 4.5,
    /// decisão G5): a baixa automática grava o recebido
    /// de fato e a decomposição fecha a composição
    /// fotografada; o índice único (título, transação)
    /// barra baixar a mesma transação duas vezes.
    /// </summary>
    public async Task<Guid> InserirBaixaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string tipo, long valorCentavos,
        DateTime dataBaixa, string? formaRecebimento, string origem,
        string? observacao, Guid? registradoPor, Guid? estornoDeId,
        long? valorJurosCentavos, long? valorMultaCentavos,
        long? valorPrincipalCentavos,
        string? idTransacaoProvedor,
        long diferencaToleranciaCentavos,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO baixa
                (titulo_id, tipo, valor_centavos, data_baixa, origem,
                 forma_recebimento, observacao, registrado_por,
                 estorno_de_id, valor_juros_centavos,
                 valor_multa_centavos, valor_principal_centavos,
                 id_transacao_provedor,
                 diferenca_tolerancia_centavos)
            VALUES
                (@TituloId, @Tipo, @ValorCentavos, @DataBaixa, @Origem,
                 @FormaRecebimento, @Observacao, @RegistradoPor,
                 @EstornoDeId, @ValorJurosCentavos,
                 @ValorMultaCentavos, @ValorPrincipalCentavos,
                 @IdTransacaoProvedor,
                 @DiferencaToleranciaCentavos)
            RETURNING id
            """;
        try
        {
            return await connection.ExecuteScalarAsync<Guid>(
                new CommandDefinition(sql,
                    new
                    {
                        TituloId = tituloId, Tipo = tipo,
                        ValorCentavos = valorCentavos,
                        DataBaixa = dataBaixa.Date, Origem = origem,
                        FormaRecebimento = formaRecebimento,
                        Observacao = observacao,
                        RegistradoPor = registradoPor,
                        EstornoDeId = estornoDeId,
                        ValorJurosCentavos = valorJurosCentavos,
                        ValorMultaCentavos = valorMultaCentavos,
                        ValorPrincipalCentavos = valorPrincipalCentavos,
                        IdTransacaoProvedor = idTransacaoProvedor,
                        DiferencaToleranciaCentavos =
                            diferencaToleranciaCentavos,
                    },
                    transaction: transaction, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.SqlState == "P0001")
        {
            // Trigger de saldo: excesso de principal, estorno
            // acima do baixado ou título cancelado (decisão D5).
            throw new BaixaRejeitadaException(TraduzirRejeicaoBaixa(ex.MessageText));
        }
    }

    private static string TraduzirRejeicaoBaixa(string mensagemBanco)
    {
        if (mensagemBanco.Contains("cancelado", StringComparison.OrdinalIgnoreCase))
            return "Título cancelado não aceita baixa.";
        if (mensagemBanco.Contains("Estorno", StringComparison.OrdinalIgnoreCase))
            return "Estorno acima do total baixado do título.";
        return "Valor acima do saldo do título. Excedente não vira baixa.";
    }

    public async Task<bool> MarcarTituloRenegociadoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, CancellationToken ct = default)
    {
        // Só título aberto vira renegociado (decisão E4): a
        // condição no UPDATE fecha a corrida com baixa ou outra
        // renegociação na mesma leitura.
        const string sql = """
            UPDATE titulo SET status = 'renegociado'
            WHERE id = @TituloId AND status = 'aberto'
            """;
        var afetados = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new { TituloId = tituloId },
                transaction: transaction, cancellationToken: ct));
        return afetados == 1;
    }

    public async Task<IReadOnlyList<Domain.ValueObjects.TituloQuitado>>
        ListarTitulosQuitadosAsync(
            IDbConnection connection, IDbTransaction transaction,
            Guid contratoId, CancellationToken ct = default)
    {
        // Quitado = status baixado mantido pela trigger. A data da
        // quitação é a data da baixa que completou o valor: a
        // maior data_baixa entre as baixas do título (estorno que
        // reabre tira o título da lista pelo status).
        //
        // Período renegociado (tarefa 2.7, decisão E4) conta uma
        // vez só quando toda a cadeia do acordo quitou: existe
        // descendente e toda folha da cadeia (descendente sem
        // filho) está baixada — parcelamento só estende depois
        // da última parcela, re-renegociação segue a cadeia até
        // a folha. Meses são os do maior título da cadeia: na
        // junção o acordo fotografou os dois períodos e a
        // vigência estende os dois. DataQuitacao é a maior data
        // de baixa dos descendentes.
        const string sql = """
            WITH RECURSIVE cadeia AS (
                SELECT t.id AS raiz_id, t.id, t.status,
                       t.meses_fotografados, 0 AS nivel
                FROM titulo t
                WHERE t.contrato_id = @ContratoId
                  AND t.tipo = 'periodo'
                UNION ALL
                SELECT c.raiz_id, filho.id, filho.status,
                       filho.meses_fotografados, c.nivel + 1
                FROM cadeia c
                JOIN titulo filho
                  ON filho.titulo_origem_id = c.id
            )
            SELECT GREATEST(
                       COALESCE(raiz.meses_fotografados, 1),
                       COALESCE((SELECT MAX(c.meses_fotografados)
                                 FROM cadeia c
                                 WHERE c.raiz_id = raiz.id
                                   AND c.nivel > 0), 1))::integer
                       AS "MesesFotografados",
                   (CASE WHEN raiz.status = 'baixado' THEN
                        (SELECT MAX(b.data_baixa)
                           FROM baixa b
                          WHERE b.titulo_id = raiz.id
                            AND b.tipo = 'baixa')
                    ELSE
                        (SELECT MAX(b.data_baixa)
                           FROM baixa b
                           JOIN cadeia c ON c.id = b.titulo_id
                          WHERE c.raiz_id = raiz.id
                            AND c.nivel > 0
                            AND b.tipo = 'baixa')
                    END)::timestamp AS "DataQuitacao"
            FROM titulo raiz
            WHERE raiz.contrato_id = @ContratoId
              AND raiz.tipo = 'periodo'
              AND (raiz.status = 'baixado'
                   OR (raiz.status = 'renegociado'
                       AND EXISTS (SELECT 1 FROM cadeia c
                                   WHERE c.raiz_id = raiz.id
                                     AND c.nivel > 0)
                       AND NOT EXISTS (
                           SELECT 1 FROM cadeia folha
                           WHERE folha.raiz_id = raiz.id
                             AND folha.nivel > 0
                             AND folha.status <> 'baixado'
                             AND NOT EXISTS (
                                 SELECT 1 FROM titulo filho
                                 WHERE filho.titulo_origem_id
                                       = folha.id))))
            ORDER BY raiz.numero, raiz.periodo_inicio
            """;
        var itens = await connection.QueryAsync<Domain.ValueObjects.TituloQuitado>(
            new CommandDefinition(sql,
                new { ContratoId = contratoId },
                transaction: transaction, cancellationToken: ct));
        return itens.AsList();
    }

    public async Task<bool> CompraUnicaQuitadaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, CancellationToken ct = default)
    {
        // Quitada por completo: existe título, nenhum aberto ou
        // cancelado e ao menos um baixado. Parcela renegociada
        // com acordo baixado é definitiva (tarefa 2.7); acordo
        // aberto ou título cancelado bloqueia.
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM titulo WHERE contrato_id = @ContratoId)
               AND NOT EXISTS (SELECT 1 FROM titulo
                                WHERE contrato_id = @ContratoId
                                  AND status IN ('aberto', 'cancelado'))
               AND EXISTS (SELECT 1 FROM titulo
                            WHERE contrato_id = @ContratoId
                              AND status = 'baixado')
            """;
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(sql,
                new { ContratoId = contratoId },
                transaction: transaction, cancellationToken: ct));
    }

    public async Task AtualizarVigenciaLicencaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid licencaId, DateTime dataInicio, DateTime dataFim,
        CancellationToken ct = default)
    {
        // Vigência técnica que a validação lê (spec 4.3): cria o
        // período se a licença ainda não tem; se tem, só o fim
        // muda. renovacao_automatica fica como está.
        const string sql = """
            INSERT INTO licenca_periodo
                (licenca_id, data_inicio, data_fim, renovacao_automatica)
            VALUES (@LicencaId, @DataInicio, @DataFim, FALSE)
            ON CONFLICT (licenca_id)
            DO UPDATE SET data_fim = EXCLUDED.data_fim
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                LicencaId = licencaId,
                DataInicio = dataInicio.Date,
                DataFim = dataFim.Date,
            },
            transaction: transaction, cancellationToken: ct));
    }

    public async Task AtualizarStatusContratoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string status, CancellationToken ct = default)
    {
        const string sql = """
            UPDATE contrato SET status = @Status WHERE id = @ContratoId
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new { ContratoId = contratoId, Status = status },
            transaction: transaction, cancellationToken: ct));
    }

    // -----------------------------------------------------------------
    // Ampliação e redução de quantidade (tarefa 1.5, decisões
    // 0.3/D6): ampliação sobe contrato e licença na hora; redução
    // fica em quantidade_pendente até o próximo título.
    // -----------------------------------------------------------------
    public async Task AtualizarQuantidadeContratoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, int quantidadeContratada,
        long valorPeriodoCentavos, int? quantidadePendente,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE contrato
            SET quantidade_contratada = @QuantidadeContratada,
                valor_periodo_centavos = @ValorPeriodoCentavos,
                quantidade_pendente = @QuantidadePendente
            WHERE id = @ContratoId
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId,
                QuantidadeContratada = quantidadeContratada,
                ValorPeriodoCentavos = valorPeriodoCentavos,
                QuantidadePendente = quantidadePendente,
            },
            transaction: transaction, cancellationToken: ct));
    }

    public async Task AtualizarQuantidadeLicencaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid licencaId, string tipoContagem, int quantidade,
        CancellationToken ct = default)
    {
        // Limite técnico que a validação lê, por tipo de contagem.
        // Upsert: licença sem detalhe desse tipo ganha a linha com
        // a quantidade do contrato.
        var sql = tipoContagem == "instalacao"
            ? """
              INSERT INTO licenca_instalacao (licenca_id, quantidade_maxima)
              VALUES (@LicencaId, @Quantidade)
              ON CONFLICT (licenca_id)
              DO UPDATE SET quantidade_maxima = EXCLUDED.quantidade_maxima
              """
            : """
              INSERT INTO licenca_usuarios (licenca_id, quantidade_maxima)
              VALUES (@LicencaId, @Quantidade)
              ON CONFLICT (licenca_id)
              DO UPDATE SET quantidade_maxima = EXCLUDED.quantidade_maxima
              """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new { LicencaId = licencaId, Quantidade = quantidade },
            transaction: transaction, cancellationToken: ct));
    }

    // -----------------------------------------------------------------
    // Migração de periodicidade (Fase 5, tarefa 5.6, decisão
    // H7, leituras A5/A6): lista dos dados reais, troca
    // pendente no contrato e aplicação na geração do próximo
    // título, sem mudar título já gerado e sem tabela de
    // campanha.
    // -----------------------------------------------------------------

    /// <summary>
    /// Contratos mensais ativos do vendedor com os
    /// dados crus da elegibilidade (A5): cobertura de
    /// títulos já gerados, períodos pagos (título de
    /// período ou acordo baixado) e título vencido com
    /// saldo de principal na referência — a mesma conta
    /// de saldo da carteira vencida. Tenant-scoped.
    /// </summary>
    public async Task<IReadOnlyList<DadosContratoMigracaoResult>>
        ListarDadosMigracaoPeriodicidadeAsync(
            Guid idCliente, DateTime referencia,
            CancellationToken ct = default)
    {
        var sql = """
            SELECT c.id                    AS "ContratoId",
                   c.cliente_nome          AS "ClienteNome",
                   a.titulo                AS "AplicativoTitulo",
                   c.tipo_contagem         AS "TipoContagem",
                   c.quantidade_contratada AS "QuantidadeContratada",
                   c.quantidade_pendente   AS "QuantidadePendente",
                   c.periodicidade         AS "PeriodicidadeAtual",
                   c.preco_unitario_centavos
                                           AS "PrecoUnitarioAtualCentavos",
                   c.desconto_percentual   AS "DescontoAtualPercentual",
                   c.valor_periodo_centavos
                                           AS "ValorPeriodoAtualCentavos",
                   c.data_inicio::timestamp AS "DataInicio",
                   c.periodo_teste_dias    AS "PeriodoTesteDias",
                   (SELECT MAX(t.periodo_fim)::timestamp
                    FROM titulo t
                    WHERE t.contrato_id = c.id
                      AND (t.tipo = 'periodo'
                           OR (t.tipo = 'renegociacao'
                               AND t.status <> 'cancelado'))
                      AND t.periodo_fim IS NOT NULL)
                                           AS "CoberturaFim",
                   (SELECT COUNT(*)::integer FROM titulo t
                    WHERE t.contrato_id = c.id
                      AND t.tipo IN ('periodo', 'renegociacao')
                      AND t.status = 'baixado')
                                           AS "PeriodosPagos",
                   EXISTS (SELECT 1 FROM titulo t
                           WHERE t.contrato_id = c.id
                             AND t.status = 'aberto'
                             AND t.vencimento
                                 < @Referencia::date
                             AND t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                                 > 0)
                                           AS "TemTituloVencido",
                   c.periodicidade_pendente
                                           AS "PeriodicidadePendente",
                   c.preco_unitario_pendente_centavos
                                           AS "PrecoUnitarioPendenteCentavos",
                   c.desconto_pendente_percentual
                                           AS "DescontoPendentePercentual"
            FROM contrato c
            LEFT JOIN licenca l   ON l.id = c.licenca_id
            LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
            WHERE c.id_cliente = @IdCliente
              AND c.tipo = 'assinatura'
              AND c.periodicidade = 'mensal'
              AND c.status = 'ativo'
              AND c.preco_unitario_centavos IS NOT NULL
              AND c.data_inicio IS NOT NULL
            ORDER BY c.cliente_nome, c.criado_em, c.id
            """;
        using var conn = _factory.CreateConnection();
        var itens = await conn
            .QueryAsync<DadosContratoMigracaoResult>(
                new CommandDefinition(sql,
                    new
                    {
                        IdCliente = idCliente,
                        Referencia = referencia,
                    },
                    cancellationToken: ct));
        return itens.AsList();
    }

    /// <summary>
    /// Registra, substitui ou cancela (periodicidade
    /// nula) a troca pendente, na transação. O período
    /// corrente e o título já gerado não mudam: a troca
    /// só entra na geração do próximo título.
    /// </summary>
    public async Task AtualizarMigracaoPendenteAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string? periodicidadePendente,
        long? precoUnitarioPendenteCentavos,
        decimal? descontoPendentePercentual,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE contrato
            SET periodicidade_pendente = @PeriodicidadePendente,
                preco_unitario_pendente_centavos =
                    @PrecoUnitarioPendenteCentavos,
                desconto_pendente_percentual =
                    @DescontoPendentePercentual
            WHERE id = @ContratoId
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId,
                PeriodicidadePendente = periodicidadePendente,
                PrecoUnitarioPendenteCentavos =
                    precoUnitarioPendenteCentavos,
                DescontoPendentePercentual =
                    descontoPendentePercentual,
            },
            transaction: transaction, cancellationToken: ct));
    }

    /// <summary>
    /// Aplica a troca pendente na geração do próximo
    /// título, na mesma transação: termos novos viram
    /// vigentes, pendência limpa, âncora do ciclo novo
    /// é o início do período do título que nasceu e os
    /// termos do ciclo anterior ficam para a projeção
    /// dos meses antes da virada.
    /// </summary>
    public async Task AplicarMigracaoPeriodicidadeAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string periodicidadeNova,
        long precoUnitarioNovoCentavos,
        decimal descontoNovoPercentual,
        long valorPeriodoNovoCentavos,
        DateTime inicioCicloAtual,
        string periodicidadeAnterior,
        long valorPeriodoAnteriorCentavos,
        DateTime? inicioCicloAnterior,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE contrato
            SET periodicidade = @PeriodicidadeNova,
                preco_unitario_centavos =
                    @PrecoUnitarioNovoCentavos,
                desconto_percentual = @DescontoNovoPercentual,
                valor_periodo_centavos =
                    @ValorPeriodoNovoCentavos,
                periodicidade_pendente = NULL,
                preco_unitario_pendente_centavos = NULL,
                desconto_pendente_percentual = NULL,
                inicio_ciclo_atual = @InicioCicloAtual::date,
                periodicidade_anterior =
                    @PeriodicidadeAnterior,
                valor_periodo_anterior_centavos =
                    @ValorPeriodoAnteriorCentavos,
                inicio_ciclo_anterior =
                    @InicioCicloAnterior::date
            WHERE id = @ContratoId
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId,
                PeriodicidadeNova = periodicidadeNova,
                PrecoUnitarioNovoCentavos =
                    precoUnitarioNovoCentavos,
                DescontoNovoPercentual = descontoNovoPercentual,
                ValorPeriodoNovoCentavos =
                    valorPeriodoNovoCentavos,
                InicioCicloAtual = inicioCicloAtual.Date,
                PeriodicidadeAnterior = periodicidadeAnterior,
                ValorPeriodoAnteriorCentavos =
                    valorPeriodoAnteriorCentavos,
                InicioCicloAnterior = inicioCicloAnterior?.Date,
            },
            transaction: transaction, cancellationToken: ct));
    }

    private static ContratoResult Enriquecer(ContratoResult r) => r with
    {
        CicloPorExtenso = CalculoFinanceiro.CicloPorExtenso(r.Tipo, r.Periodicidade),
        EquivalenteMensalCentavos = CalculoFinanceiro.EquivalenteMensalCentavos(
            r.ValorPeriodoCentavos,
            CalculoFinanceiro.MesesPorPeriodicidade(r.Periodicidade)),
    };

    private static ContratoDetalheResult Enriquecer(ContratoDetalheResult r) => r with
    {
        CicloPorExtenso = CalculoFinanceiro.CicloPorExtenso(r.Tipo, r.Periodicidade),
        EquivalenteMensalCentavos = CalculoFinanceiro.EquivalenteMensalCentavos(
            r.ValorPeriodoCentavos,
            CalculoFinanceiro.MesesPorPeriodicidade(r.Periodicidade)),
    };

    /// <summary>
    /// Emite a fatura do título na transação (tarefa 3.4):
    /// trava consultiva por vendedor serializa a sequência
    /// contínua (F5) — duas emissões concorrentes do mesmo
    /// vendedor esperam e recebem números distintos, e
    /// rollback libera o número sem duplicar. Título que já
    /// tem fatura devolve a existente (idempotente).
    /// </summary>
    public async Task<FaturaResult?> EmitirFaturaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, Guid? atorUsuarioId, string origem,
        CancellationToken ct = default)
    {
        const string sqlVendedor = """
            SELECT c.id_cliente
            FROM titulo t
            JOIN contrato c ON c.id = t.contrato_id
            WHERE t.id = @TituloId
            """;
        var idCliente = await connection
            .QueryFirstOrDefaultAsync<Guid?>(
                new CommandDefinition(sqlVendedor,
                    new { TituloId = tituloId },
                    transaction: transaction,
                    cancellationToken: ct));
        if (idCliente is null)
            return null;

        await connection.ExecuteAsync(new CommandDefinition(
            "SELECT pg_advisory_xact_lock("
            + "hashtextextended(@Chave, 0))",
            new
            {
                Chave = "fatura:" + idCliente.Value.ToString(
                    "D", CultureInfo.InvariantCulture),
            },
            transaction: transaction, cancellationToken: ct));

        return await EmitirFaturaCoreAsync(
            connection, transaction, tituloId,
            atorUsuarioId, origem, ct);
    }

    // Emissão com a trava do vendedor já tomada. Título do
    // acordo de renegociação emite substituta ligada à
    // fatura do original; se o original ainda não tinha
    // fatura (título anterior à Fase 3), a dele nasce
    // antes, na mesma transação, para a cadeia original →
    // substituta nunca nascer quebrada (F5).
    private async Task<FaturaResult?> EmitirFaturaCoreAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, Guid? atorUsuarioId, string origem,
        CancellationToken ct)
    {
        var existenteId = await connection
            .QueryFirstOrDefaultAsync<Guid?>(
                new CommandDefinition(
                    "SELECT id FROM fatura WHERE titulo_id = @TituloId",
                    new { TituloId = tituloId },
                    transaction: transaction,
                    cancellationToken: ct));
        if (existenteId is not null)
        {
            return await BuscarFaturaTransacaoAsync(
                connection, transaction, existenteId.Value, ct);
        }

        var foto = await connection
            .QueryFirstOrDefaultAsync<LinhaEmissaoFatura>(
                new CommandDefinition(SqlFotoEmissaoFatura,
                    new { TituloId = tituloId },
                    transaction: transaction,
                    cancellationToken: ct));
        if (foto is null)
            return null;

        Guid? faturaOrigemId = null;
        string? faturaOrigemNumero = null;
        if (foto.TituloOrigemId is { } tituloOrigemId)
        {
            var origemFatura = await EmitirFaturaCoreAsync(
                connection, transaction, tituloOrigemId,
                atorUsuarioId, origem, ct);
            faturaOrigemId = origemFatura?.Id;
            faturaOrigemNumero = origemFatura?.Numero;
        }

        var sequencia = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                "SELECT COALESCE(MAX(sequencia), 0) + 1\n"
                + "FROM fatura WHERE id_cliente = @IdCliente",
                new { foto.IdCliente },
                transaction: transaction, cancellationToken: ct));

        // Mês/ano da competência do título (início do
        // período; sem período, vencimento): a fatura de
        // fevereiro nasce 02/2027 mesmo gerada em 31/01 na
        // antecedência do job (exemplo da decisão F5).
        var competencia = foto.PeriodoInicio ?? foto.Vencimento;
        var documento = NormalizarDocumento(foto.EmissorDocumento);
        var numero = string.Create(
            CultureInfo.InvariantCulture,
            $"{competencia.Month:00}/{competencia.Year:0000}/{documento}/{sequencia:00000}");
        var faturaId = Guid.NewGuid();

        const string sqlInsert = """
            INSERT INTO fatura
                (id, id_cliente, contrato_id, titulo_id,
                 cliente_final_id, fatura_origem_id, sequencia,
                 numero, competencia_mes, competencia_ano,
                 emissor_nome, emissor_documento,
                 emissor_tipo_inscricao, emissor_email,
                 cliente_final_nome, cliente_final_documento,
                 cliente_final_email, item_descricao,
                 titulo_numero, titulo_tipo, quantidade,
                 preco_unitario_centavos, meses,
                 desconto_percentual, valor_centavos,
                 periodo_inicio, periodo_fim, vencimento,
                 multa_percentual, juros_mensal_percentual)
            VALUES
                (@Id, @IdCliente, @ContratoId, @TituloId,
                 @ClienteFinalId, @FaturaOrigemId, @Sequencia,
                 @Numero, @CompetenciaMes, @CompetenciaAno,
                 @EmissorNome, @EmissorDocumento,
                 @EmissorTipoInscricao, @EmissorEmail,
                 @ClienteFinalNome, @ClienteFinalDocumento,
                 @ClienteFinalEmail, @ItemDescricao,
                 @TituloNumero, @TituloTipo, @Quantidade,
                 @PrecoUnitarioCentavos, @Meses,
                 @DescontoPercentual, @ValorCentavos,
                 @PeriodoInicio, @PeriodoFim, @Vencimento,
                 @MultaPercentual, @JurosMensalPercentual)
            """;
        await connection.ExecuteAsync(new CommandDefinition(
            sqlInsert,
            new
            {
                Id = faturaId,
                foto.IdCliente,
                foto.ContratoId,
                TituloId = tituloId,
                foto.ClienteFinalId,
                FaturaOrigemId = faturaOrigemId,
                Sequencia = sequencia,
                Numero = numero,
                CompetenciaMes = competencia.Month,
                CompetenciaAno = competencia.Year,
                foto.EmissorNome,
                EmissorDocumento = documento,
                foto.EmissorTipoInscricao,
                foto.EmissorEmail,
                foto.ClienteFinalNome,
                foto.ClienteFinalDocumento,
                foto.ClienteFinalEmail,
                foto.ItemDescricao,
                foto.TituloNumero,
                foto.TituloTipo,
                foto.Quantidade,
                foto.PrecoUnitarioCentavos,
                foto.Meses,
                foto.DescontoPercentual,
                foto.ValorCentavos,
                PeriodoInicio = foto.PeriodoInicio?.Date,
                PeriodoFim = foto.PeriodoFim?.Date,
                Vencimento = foto.Vencimento.Date,
                foto.MultaPercentual,
                foto.JurosMensalPercentual,
            },
            transaction: transaction, cancellationToken: ct));

        var substituta = faturaOrigemId is not null;
        var dadosDepois = JsonSerializer.Serialize(new
        {
            FaturaId = faturaId,
            Numero = numero,
            Sequencia = sequencia,
            foto.ValorCentavos,
            Vencimento = foto.Vencimento.ToString(
                "yyyy-MM-dd", CultureInfo.InvariantCulture),
            FaturaOrigemId = faturaOrigemId,
            FaturaOrigemNumero = faturaOrigemNumero,
            Origem = origem,
        });
        var descricao = substituta
            ? $"Fatura substituta {numero} emitida para o título " +
              $"{foto.TituloNumero}, ligada à fatura original " +
              $"{faturaOrigemNumero}; a original fica imutável e " +
              "passa a constar renegociada."
            : $"Fatura {numero} emitida para o título " +
              $"{foto.TituloNumero}, vencimento " +
              $"{foto.Vencimento.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}.";
        await InserirEventoTrilhaTituloAsync(
            connection, transaction, foto.ContratoId, tituloId,
            substituta ? "fatura_substituta" : "fatura_emitida",
            descricao, atorUsuarioId, dadosDepois,
            origem == "automática" ? "sistema" : "vendedor", ct);

        return await BuscarFaturaTransacaoAsync(
            connection, transaction, faturaId, ct);
    }

    // Fotografia da emissão lida na transação: vendedor,
    // cliente final, item e componentes do título e a regra
    // de encargos vigente do contrato (F4). FOR UPDATE no
    // título serializa emissão concorrente do mesmo título.
    private const string SqlFotoEmissaoFatura = """
        SELECT c.id_cliente AS "IdCliente",
               c.id AS "ContratoId",
               c.cliente_final_id AS "ClienteFinalId",
               t.titulo_origem_id AS "TituloOrigemId",
               v.razao_social AS "EmissorNome",
               v.numero_inscricao AS "EmissorDocumento",
               v.tipo_inscricao AS "EmissorTipoInscricao",
               v.email AS "EmissorEmail",
               COALESCE(cf.razao_social, c.cliente_nome)
                   AS "ClienteFinalNome",
               COALESCE(cf.numero_inscricao, c.cliente_documento)
                   AS "ClienteFinalDocumento",
               COALESCE(cf.email, c.cliente_contato)
                   AS "ClienteFinalEmail",
               COALESCE(a.titulo, 'Licença de software')
                   AS "ItemDescricao",
               t.numero AS "TituloNumero",
               t.tipo AS "TituloTipo",
               t.quantidade_fotografada AS "Quantidade",
               t.preco_unitario_centavos
                   AS "PrecoUnitarioCentavos",
               t.meses_fotografados AS "Meses",
               t.desconto_percentual AS "DescontoPercentual",
               t.valor_centavos AS "ValorCentavos",
               t.periodo_inicio::timestamp AS "PeriodoInicio",
               t.periodo_fim::timestamp AS "PeriodoFim",
               t.vencimento::timestamp AS "Vencimento",
               COALESCE(cr.multa_percentual, 0)
                   AS "MultaPercentual",
               COALESCE(cr.juros_mensal_percentual, 0)
                   AS "JurosMensalPercentual"
        FROM titulo t
        JOIN contrato c ON c.id = t.contrato_id
        JOIN cliente v ON v.id = c.id_cliente
        LEFT JOIN cliente_final cf
               ON cf.id = c.cliente_final_id
              AND cf.id_cliente = c.id_cliente
        LEFT JOIN licenca l ON l.id = c.licenca_id
        LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
        LEFT JOIN LATERAL (
            SELECT multa_percentual, juros_mensal_percentual
            FROM configuracao_regua
            WHERE contrato_id = c.id
              AND (vigencia_fim IS NULL
                   OR vigencia_fim >= CURRENT_DATE)
            ORDER BY vigencia_inicio DESC, criado_em DESC
            LIMIT 1
        ) cr ON TRUE
        WHERE t.id = @TituloId
        FOR UPDATE OF t
        """;

    // Público porque o Dapper materializa por reflexão de
    // outro assembly — tipo privado aninhado não é
    // acessível a ele.
    public sealed record LinhaEmissaoFatura(
        Guid IdCliente,
        Guid ContratoId,
        Guid? ClienteFinalId,
        Guid? TituloOrigemId,
        string EmissorNome,
        string EmissorDocumento,
        int? EmissorTipoInscricao,
        string? EmissorEmail,
        string ClienteFinalNome,
        string? ClienteFinalDocumento,
        string? ClienteFinalEmail,
        string ItemDescricao,
        int TituloNumero,
        string TituloTipo,
        int? Quantidade,
        long? PrecoUnitarioCentavos,
        int? Meses,
        decimal? DescontoPercentual,
        long ValorCentavos,
        DateTime? PeriodoInicio,
        DateTime? PeriodoFim,
        DateTime Vencimento,
        decimal MultaPercentual,
        decimal JurosMensalPercentual);

    // Documento do vendedor como ele entra no número (F5):
    // sem formatação, letras maiúsculas — CNPJ alfanumérico
    // e CPF seguem a mesma regra de armazenamento da
    // inscrição; o número fotografado não muda se o
    // cadastro mudar depois (A7).
    private static string NormalizarDocumento(string documento) =>
        documento
            .Replace(".", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("/", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .ToUpperInvariant();

    private static async Task<FaturaResult?>
        BuscarFaturaTransacaoAsync(
            IDbConnection connection, IDbTransaction transaction,
            Guid faturaId, CancellationToken ct)
    {
        var sql = SqlFatura + "WHERE f.id = @Id\nLIMIT 1";
        return await connection.QueryFirstOrDefaultAsync<FaturaResult>(
            new CommandDefinition(sql, new { Id = faturaId },
                transaction: transaction, cancellationToken: ct));
    }

    public async Task<PagedResult<FaturaResult>> ListarFaturasAsync(
        Guid idCliente, string? status, string? clienteFinal,
        Guid? contratoId, int pagina, int tamanhoPagina,
        CancellationToken ct = default)
    {
        // Filtro pelo status derivado: a mesma expressão da
        // leitura decide a lista, sem segunda verdade.
        var filtro =
            "WHERE f.id_cliente = @IdCliente\n"
            + "  AND (@Status IS NULL OR "
            + SqlStatusFatura("f") + " = @Status)\n"
            + "  AND (@ClienteFinal IS NULL"
            + " OR f.cliente_final_nome ILIKE '%' || @ClienteFinal || '%')\n"
            + "  AND (@ContratoId IS NULL OR f.contrato_id = @ContratoId)\n";
        var sqlCount =
            "SELECT COUNT(*) FROM fatura f\n"
            + "JOIN titulo t ON t.id = f.titulo_id\n"
            + "JOIN contrato c ON c.id = f.contrato_id\n"
            + filtro;
        var sqlItens = SqlFatura + filtro
            + "ORDER BY f.sequencia DESC\n"
            + "LIMIT @Limite OFFSET @Offset";
        var param = new
        {
            IdCliente = idCliente, Status = status,
            ClienteFinal = clienteFinal, ContratoId = contratoId,
            Limite = tamanhoPagina,
            Offset = (pagina - 1) * tamanhoPagina,
        };
        using var conn = _factory.CreateConnection();
        var total = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition(sqlCount, param,
                cancellationToken: ct));
        var itens = (await conn.QueryAsync<FaturaResult>(
            new CommandDefinition(sqlItens, param,
                cancellationToken: ct))).AsList();
        return new PagedResult<FaturaResult>(
            itens, total, pagina, tamanhoPagina);
    }

    public async Task<FaturaResult?> BuscarFaturaAsync(
        Guid idCliente, Guid faturaId,
        CancellationToken ct = default)
    {
        var sql = SqlFatura
            + "WHERE f.id_cliente = @IdCliente AND f.id = @Id\n"
            + "LIMIT 1";
        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<FaturaResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, Id = faturaId },
                cancellationToken: ct));
    }

    // Referência fiscal na fatura (tarefa 3.6): UPDATE
    // só das colunas da referência, tenant-scoped — o
    // trigger da V025 recusa qualquer mexida na
    // fotografia da emissão. Tipo/número nulos limpam;
    // quem/quando da última atualização ficam gravados
    // e a trilha (handler, mesma transação) guarda o
    // antes/depois. Fatura de outro vendedor: nenhuma
    // linha muda e o retorno é null.
    public async Task<FaturaResult?>
        AtualizarReferenciaFiscalFaturaAsync(
            IDbConnection connection,
            IDbTransaction transaction,
            Guid idCliente, Guid faturaId,
            string? tipo, string? numero,
            Guid? atorUsuarioId,
            CancellationToken ct = default)
    {
        var linhas = await connection.ExecuteAsync(
            new CommandDefinition(
                "UPDATE fatura\n"
                + "SET referencia_fiscal_tipo = @Tipo,\n"
                + "    referencia_fiscal_numero = @Numero,\n"
                + "    referencia_fiscal_atualizada_por"
                + " = @AtorUsuarioId,\n"
                + "    referencia_fiscal_atualizada_em"
                + " = now()\n"
                + "WHERE id = @Id AND id_cliente = @IdCliente",
                new
                {
                    Id = faturaId,
                    IdCliente = idCliente,
                    Tipo = tipo,
                    Numero = numero,
                    AtorUsuarioId = atorUsuarioId,
                },
                transaction: transaction,
                cancellationToken: ct));
        return linhas == 0
            ? null
            : await BuscarFaturaTransacaoAsync(
                connection, transaction, faturaId, ct);
    }

    public async Task<FaturaResult?> BuscarFaturaDoTituloAsync(
        Guid idCliente, Guid tituloId,
        CancellationToken ct = default)
    {
        var sql = SqlFatura
            + "WHERE f.id_cliente = @IdCliente"
            + " AND f.titulo_id = @TituloId\n"
            + "LIMIT 1";
        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<FaturaResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, TituloId = tituloId },
                cancellationToken: ct));
    }
}
