using System.Data;
using System.Globalization;
using Dapper;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;
using LicenciamentoSoftware.Domain.ValueObjects;
using Npgsql;

namespace LicenciamentoSoftware.Infrastructure.Persistence.Repositories;

/// <summary>
/// Contratos do módulo financeiro (Fase 1, tarefas 1.1/1.2).
/// Leituras abrem conexão própria (padrão do projeto); escritas
/// participam da conexão/transação da unidade de trabalho para
/// contrato + régua + trilha gravarem atomicamente.
/// </summary>
public sealed class ContratoRepository(DbConnectionFactory factory) : IContratoRepository
{
    private readonly DbConnectionFactory _factory = factory;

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

    public async Task<IReadOnlyList<ReguaSugestaoResult>> ListarReguaGlobalAsync(
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT periodicidade     AS "Periodicidade",
                   dias_carencia    AS "DiasCarencia",
                   dias_ate_restrito AS "DiasAteRestrito",
                   dias_ate_suspensao AS "DiasAteSuspensao",
                   prazo_x_dias     AS "PrazoXDias"
            FROM configuracao_regua
            WHERE contrato_id IS NULL
              AND id_cliente IS NULL
              AND periodicidade IS NOT NULL
              AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
            ORDER BY dias_ate_suspensao
            """;
        using var conn = _factory.CreateConnection();
        var rows = await conn.QueryAsync<dynamic>(
            new CommandDefinition(sql, cancellationToken: ct));
        return rows.Select(MapRegua).ToList();
    }

    public async Task<ReguaSugestaoResult?> BuscarReguaGlobalAsync(
        string periodicidade, CancellationToken ct = default)
    {
        const string sql = """
            SELECT periodicidade     AS "Periodicidade",
                   dias_carencia    AS "DiasCarencia",
                   dias_ate_restrito AS "DiasAteRestrito",
                   dias_ate_suspensao AS "DiasAteSuspensao",
                   prazo_x_dias     AS "PrazoXDias"
            FROM configuracao_regua
            WHERE contrato_id IS NULL
              AND id_cliente IS NULL
              AND periodicidade = @Periodicidade
              AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
            ORDER BY vigencia_inicio DESC, criado_em DESC
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
            new CommandDefinition(sql,
                new { Periodicidade = periodicidade }, cancellationToken: ct));
        return row is null ? null : MapRegua(row);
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
               lp.data_fim::timestamp AS "VigenciaFim"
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
        var sql = SqlLicencaDisponivel + """
            WHERE l.id = @LicencaId AND l.id_cliente = @IdCliente
            LIMIT 1
            """;
        using var conn = _factory.CreateConnection();
        var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, LicencaId = licencaId },
                cancellationToken: ct));
        return row is null ? null : MapLicenca(row);
    }

    public async Task<IReadOnlyList<LicencaDisponivelResult>> ListarLicencasDisponiveisAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        // Decisão D1: só licença ativa ainda não vinculada a nenhum
        // contrato — nem ativo, nem cancelado, nem encerrado.
        var sql = SqlLicencaDisponivel + """
            WHERE l.id_cliente = @IdCliente
              AND l.ativo = TRUE
              AND NOT EXISTS (
                    SELECT 1 FROM contrato c WHERE c.licenca_id = l.id)
            ORDER BY cf.razao_social, a.titulo
            """;
        using var conn = _factory.CreateConnection();
        var rows = await conn.QueryAsync<dynamic>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente }, cancellationToken: ct));
        return rows.Select(MapLicenca).ToList();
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
            SELECT COUNT(*)::int FROM contrato c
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
                   ''::text                    AS "CicloPorExtenso",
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
                   c.criado_em                 AS "CriadoEm"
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
        var rows = await conn.QueryAsync<dynamic>(
            new CommandDefinition(sqlItens, param, cancellationToken: ct));
        var itens = rows
            .Select(MapContrato)
            .Select(r => Enriquecer(r))
            .ToList();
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
                   lp.data_fim::timestamp      AS "LicencaVigenciaFim",
                   c.tipo                      AS "Tipo",
                   c.periodicidade             AS "Periodicidade",
                   ''::text                    AS "CicloPorExtenso",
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
                   c.criado_em                 AS "CriadoEm"
            FROM contrato c
            LEFT JOIN licenca l        ON l.id = c.licenca_id
            LEFT JOIN aplicacao a      ON a.id = l.id_aplicativo
            LEFT JOIN licenca_periodo lp ON lp.licenca_id = l.id
            LEFT JOIN LATERAL (
                SELECT dias_carencia, dias_ate_restrito,
                       dias_ate_suspensao, prazo_x_dias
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
        var row = await conn.QueryFirstOrDefaultAsync<dynamic>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, Id = id }, cancellationToken: ct));
        return row is null
            ? null
            : Enriquecer(MapContratoDetalhe(row));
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
        var rows = await conn.QueryAsync<dynamic>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, ContratoId = contratoId },
                cancellationToken: ct));
        return rows.Select(MapEvento).ToList();
    }

    public async Task InserirContratoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Contrato contrato, CancellationToken ct = default)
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
                 referencia_fiscal, status, criado_em)
            VALUES
                (@Id, @IdCliente, @ClienteFinalId, @ClienteNome,
                 @ClienteDocumento, @ClienteContato, @LicencaId, @Tipo,
                 @Periodicidade, @TipoContagem, @QuantidadeContratada,
                 @PrecoUnitarioCentavos, @DescontoPercentual,
                 @ValorPeriodoCentavos, @DataInicio, @DiaVencimento,
                 @PeriodoTesteDias, @NumeroParcelas,
                 @GerarPrimeiroTituloAutomatico, @PoliticaPosQuitacao,
                 @RegraAmpliacao, @RegraTransferencia, @PoliticaDevolucao,
                 @ReferenciaFiscal, @Status, @CriadoEm)
            """;
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(sql, contrato,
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
        int prazoXDias, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO configuracao_regua
                (contrato_id, id_cliente, periodicidade, dias_carencia,
                 dias_ate_restrito, dias_ate_suspensao, prazo_x_dias,
                 vigencia_inicio)
            VALUES
                (@ContratoId, @IdCliente, @Periodicidade, @DiasCarencia,
                 @DiasAteRestrito, @DiasAteSuspensao, @PrazoXDias,
                 CURRENT_DATE)
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId, IdCliente = idCliente,
                Periodicidade = periodicidade, DiasCarencia = diasCarencia,
                DiasAteRestrito = diasAteRestrito,
                DiasAteSuspensao = diasAteSuspensao, PrazoXDias = prazoXDias,
            },
            transaction: transaction, cancellationToken: ct));
    }

    public async Task InserirEventoTrilhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO evento_trilha
                (contrato_id, tipo_evento, descricao, ator,
                 ator_usuario_id, dados_depois)
            VALUES
                (@ContratoId, @TipoEvento, @Descricao, 'vendedor',
                 @AtorUsuarioId, @DadosDepois::jsonb)
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId, TipoEvento = tipoEvento,
                Descricao = descricao, AtorUsuarioId = atorUsuarioId,
                DadosDepois = dadosDepoisJson,
            },
            transaction: transaction, cancellationToken: ct));
    }

    // -----------------------------------------------------------------
    // Mapeamento manual das leituras (mesmo padrão de
    // LicencaGestaoRepository.MapRow): os records de resultado têm
    // campos anuláveis vindos de LEFT JOIN/expressões, e o
    // mapeamento por construtor do Dapper não é confiável nesse
    // cenário. Conversões explícitas toleram os tipos que o
    // PostgreSQL/Npgsql devolve (bigint, numeric, date, timestamptz).
    // -----------------------------------------------------------------

    // Coluna anulável de LEFT JOIN/expressão chega como DBNull na
    // linha dinâmica do Dapper — tratar como null em tudo.
    private static bool EhNulo(object? v) => v is null or DBNull;
    private static string? Str(object? v) => v as string;
    private static int? IntN(object? v) =>
        EhNulo(v) ? null : Convert.ToInt32(v, CultureInfo.InvariantCulture);
    private static long? LongN(object? v) =>
        EhNulo(v) ? null : Convert.ToInt64(v, CultureInfo.InvariantCulture);
    private static Guid? GuidN(object? v) =>
        EhNulo(v) ? null : (Guid)v!;
    private static bool? BoolN(object? v) =>
        EhNulo(v) ? null : Convert.ToBoolean(v, CultureInfo.InvariantCulture);
    private static DateTime? DateN(object? v) => v switch
    {
        null or DBNull => null,
        DateTime dt => dt,
        DateOnly d => d.ToDateTime(TimeOnly.MinValue),
        _ => Convert.ToDateTime(v, CultureInfo.InvariantCulture),
    };

    private static ReguaSugestaoResult MapRegua(dynamic r) => new(
        Periodicidade: (string)r.Periodicidade,
        DiasCarencia: Convert.ToInt32((object)r.DiasCarencia, CultureInfo.InvariantCulture),
        DiasAteRestrito: Convert.ToInt32((object)r.DiasAteRestrito, CultureInfo.InvariantCulture),
        DiasAteSuspensao: Convert.ToInt32((object)r.DiasAteSuspensao, CultureInfo.InvariantCulture),
        PrazoXDias: Convert.ToInt32((object)r.PrazoXDias, CultureInfo.InvariantCulture));

    private static LicencaDisponivelResult MapLicenca(dynamic r) => new(
        Id: (Guid)r.Id,
        AplicativoTitulo: (string)r.AplicativoTitulo,
        ClienteFinalId: (Guid)r.ClienteFinalId,
        ClienteFinalRazaoSocial: (string)r.ClienteFinalRazaoSocial,
        ClienteFinalDocumento: (string)r.ClienteFinalDocumento,
        ClienteFinalEmail: (string)r.ClienteFinalEmail,
        Ativo: Convert.ToBoolean((object)r.Ativo, CultureInfo.InvariantCulture),
        TipoContagemSugerido: Str((object?)r.TipoContagemSugerido),
        QuantidadeSugerida: IntN((object?)r.QuantidadeSugerida),
        VigenciaFim: DateN((object?)r.VigenciaFim));

    private static ContratoResult MapContrato(dynamic r) => new(
        Id: (Guid)r.Id,
        LicencaId: (Guid)r.LicencaId,
        ClienteFinalId: GuidN((object?)r.ClienteFinalId),
        ClienteNome: (string)r.ClienteNome,
        AplicativoTitulo: Str((object?)r.AplicativoTitulo),
        Tipo: (string)r.Tipo,
        Periodicidade: Str((object?)r.Periodicidade),
        CicloPorExtenso: string.Empty,
        TipoContagem: Str((object?)r.TipoContagem),
        QuantidadeContratada: Convert.ToInt32((object)r.QuantidadeContratada, CultureInfo.InvariantCulture),
        PrecoUnitarioCentavos: LongN((object?)r.PrecoUnitarioCentavos),
        DescontoPercentual: Convert.ToDecimal((object)r.DescontoPercentual, CultureInfo.InvariantCulture),
        ValorPeriodoCentavos: Convert.ToInt64((object)r.ValorPeriodoCentavos, CultureInfo.InvariantCulture),
        EquivalenteMensalCentavos: 0,
        DataInicio: DateN((object?)r.DataInicio),
        DiaVencimento: IntN((object?)r.DiaVencimento),
        PeriodoTesteDias: Convert.ToInt32((object)r.PeriodoTesteDias, CultureInfo.InvariantCulture),
        NumeroParcelas: IntN((object?)r.NumeroParcelas),
        Status: (string)r.Status,
        CriadoEm: DateN((object?)r.CriadoEm)!.Value);

    private static ContratoDetalheResult MapContratoDetalhe(dynamic r) => new(
        Id: (Guid)r.Id,
        LicencaId: (Guid)r.LicencaId,
        ClienteFinalId: GuidN((object?)r.ClienteFinalId),
        ClienteNome: (string)r.ClienteNome,
        ClienteDocumento: Str((object?)r.ClienteDocumento),
        ClienteContato: Str((object?)r.ClienteContato),
        AplicativoTitulo: Str((object?)r.AplicativoTitulo),
        LicencaAtivo: BoolN((object?)r.LicencaAtivo),
        LicencaVigenciaFim: DateN((object?)r.LicencaVigenciaFim),
        Tipo: (string)r.Tipo,
        Periodicidade: Str((object?)r.Periodicidade),
        CicloPorExtenso: string.Empty,
        TipoContagem: Str((object?)r.TipoContagem),
        QuantidadeContratada: Convert.ToInt32((object)r.QuantidadeContratada, CultureInfo.InvariantCulture),
        PrecoUnitarioCentavos: LongN((object?)r.PrecoUnitarioCentavos),
        DescontoPercentual: Convert.ToDecimal((object)r.DescontoPercentual, CultureInfo.InvariantCulture),
        ValorPeriodoCentavos: Convert.ToInt64((object)r.ValorPeriodoCentavos, CultureInfo.InvariantCulture),
        EquivalenteMensalCentavos: 0,
        DataInicio: DateN((object?)r.DataInicio),
        DiaVencimento: IntN((object?)r.DiaVencimento),
        PeriodoTesteDias: Convert.ToInt32((object)r.PeriodoTesteDias, CultureInfo.InvariantCulture),
        NumeroParcelas: IntN((object?)r.NumeroParcelas),
        GerarPrimeiroTituloAutomatico: Convert.ToBoolean((object)r.GerarPrimeiroTituloAutomatico, CultureInfo.InvariantCulture),
        PoliticaPosQuitacao: Str((object?)r.PoliticaPosQuitacao),
        RegraAmpliacao: Str((object?)r.RegraAmpliacao),
        RegraTransferencia: Str((object?)r.RegraTransferencia),
        PoliticaDevolucao: Str((object?)r.PoliticaDevolucao),
        ReferenciaFiscal: Str((object?)r.ReferenciaFiscal),
        Status: (string)r.Status,
        ReguaDiasCarencia: IntN((object?)r.ReguaDiasCarencia),
        ReguaDiasAteRestrito: IntN((object?)r.ReguaDiasAteRestrito),
        ReguaDiasAteSuspensao: IntN((object?)r.ReguaDiasAteSuspensao),
        ReguaPrazoXDias: IntN((object?)r.ReguaPrazoXDias),
        CriadoEm: DateN((object?)r.CriadoEm)!.Value);

    private static EventoTrilhaResult MapEvento(dynamic r) => new(
        Id: (Guid)r.Id,
        TipoEvento: (string)r.TipoEvento,
        Descricao: Str((object?)r.Descricao),
        Ator: (string)r.Ator,
        CriadoEm: DateN((object?)r.CriadoEm)!.Value);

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
}
