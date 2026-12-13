using System.Data;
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
        const string sqlContrato = """
            SELECT c.status                    AS "StatusContrato",
                   cr.dias_carencia            AS "DiasCarencia",
                   cr.dias_ate_restrito        AS "DiasAteRestrito",
                   cr.dias_ate_suspensao       AS "DiasAteSuspensao",
                   cr.prazo_x_dias             AS "PrazoXDias",
                   cr.dias_ate_cancelamento    AS "DiasAteCancelamento",
                   c.modo_aplicacao_estagios   AS "ModoAplicacaoEstagios",
                   c.adiar_efeito_fim_semana   AS "AdiarEfeitoFimSemana"
            FROM contrato c
            LEFT JOIN LATERAL (
                SELECT dias_carencia, dias_ate_restrito,
                       dias_ate_suspensao, prazo_x_dias,
                       dias_ate_cancelamento
                FROM configuracao_regua
                WHERE contrato_id = c.id
                  AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
                ORDER BY vigencia_inicio DESC, criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            WHERE c.id = @ContratoId AND c.id_cliente = @IdCliente
            LIMIT 1
            """;
        const string sqlTitulos = """
            SELECT t.id              AS "Id",
                   t.numero          AS "Numero",
                   t.vencimento::timestamp AS "Vencimento",
                   (t.valor_centavos - COALESCE((
                       SELECT SUM(b.valor_centavos) FROM baixa b
                       WHERE b.titulo_id = t.id), 0))::bigint
                                     AS "SaldoCentavos",
                   t.status          AS "Status"
            FROM titulo t
            WHERE t.contrato_id = @ContratoId
              AND t.status = 'aberto'
              AND t.valor_centavos - COALESCE((
                      SELECT SUM(b.valor_centavos) FROM baixa b
                      WHERE b.titulo_id = t.id), 0) > 0
            ORDER BY t.vencimento, t.numero
            """;
        using var conn = _factory.CreateConnection();
        var linha = await conn.QueryFirstOrDefaultAsync<LinhaDadosRegua>(
            new CommandDefinition(sqlContrato,
                new { IdCliente = idCliente, ContratoId = contratoId },
                cancellationToken: ct));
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
                cancellationToken: ct))).AsList();

        return new DadosReguaContratoResult(
            linha.StatusContrato,
            linha.DiasCarencia.Value,
            linha.DiasAteRestrito.Value,
            linha.DiasAteSuspensao.Value,
            linha.PrazoXDias.Value,
            linha.DiasAteCancelamento.Value,
            linha.ModoAplicacaoEstagios,
            linha.AdiarEfeitoFimSemana,
            titulos);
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
        bool AdiarEfeitoFimSemana);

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
                         WHERE t.contrato_id = c.id)
                           < COALESCE(c.numero_parcelas, 1)
                       OR EXISTS (SELECT 1 FROM titulo t
                                  WHERE t.contrato_id = c.id
                                    AND t.status <> 'baixado')
                   ))                          AS "LicencaProvisoria",
                   c.quantidade_pendente       AS "QuantidadePendente"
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
    // Títulos (tarefa 1.3). Situação exibida calculada da data:
    // aberto + vencimento >= hoje = a_vencer; aberto + vencido =
    // vencido. O status gravado nunca vira "vencido" nem
    // "renegociado" nesta fase. Saldo = valor - soma das baixas
    // (estorno entra negativo e reabre o saldo).
    // -----------------------------------------------------------------
    private const string SqlTitulo = """
        SELECT t.id                        AS "Id",
               t.contrato_id               AS "ContratoId",
               c.cliente_nome              AS "ClienteNome",
               a.titulo                    AS "AplicativoTitulo",
               t.numero                    AS "Numero",
               t.tipo                      AS "Tipo",
               t.valor_centavos            AS "ValorCentavos",
               (t.valor_centavos - COALESCE((
                   SELECT SUM(b.valor_centavos) FROM baixa b
                   WHERE b.titulo_id = t.id), 0))::bigint
                                           AS "SaldoCentavos",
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
               t.criado_em                 AS "CriadoEm"
        FROM titulo t
        JOIN contrato c ON c.id = t.contrato_id
        LEFT JOIN licenca l   ON l.id = c.licenca_id
        LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
        """;

    private const string SqlFiltroSituacao = """
        (@Situacao IS NULL
         OR (@Situacao = 'aberto' AND t.status = 'aberto')
         OR (@Situacao = 'a_vencer' AND t.status = 'aberto'
             AND t.vencimento >= CURRENT_DATE)
         OR (@Situacao = 'vencido' AND t.status = 'aberto'
             AND t.vencimento < CURRENT_DATE)
         OR (@Situacao IN ('baixado', 'cancelado') AND t.status = @Situacao))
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
        var itens = (await conn.QueryAsync<TituloResult>(
            new CommandDefinition(sqlItens, param, cancellationToken: ct))).AsList();
        return new PagedResult<TituloResult>(itens, total, pagina, tamanhoPagina);
    }

    public async Task<IReadOnlyList<TituloResult>> ListarTitulosDoContratoAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default)
    {
        var sql = SqlTitulo + "\n"
            + "WHERE c.id_cliente = @IdCliente AND t.contrato_id = @ContratoId\n"
            + "ORDER BY t.numero";
        using var conn = _factory.CreateConnection();
        var itens = await conn.QueryAsync<TituloResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, ContratoId = contratoId },
                cancellationToken: ct));
        return itens.AsList();
    }

    // -----------------------------------------------------------------
    // Resumo do vendedor (tarefa 1.6): previsão simples somando o
    // SALDO dos títulos abertos por vencimento — vencidos
    // (< hoje), próximos 30 dias (hoje até hoje+30) e mês seguinte
    // (mês civil seguinte). "Hoje" é o CURRENT_DATE do banco, o
    // mesmo da situação exibida. Baixado/cancelado não entra;
    // baixa parcial já abateu o saldo. Sem encargos (Fase 2).
    // -----------------------------------------------------------------
    public async Task<ResumoFinanceiroResult> ObterResumoAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        const string sql = """
            WITH abertos AS (
                SELECT t.vencimento,
                       (t.valor_centavos - COALESCE((
                           SELECT SUM(b.valor_centavos) FROM baixa b
                           WHERE b.titulo_id = t.id), 0)) AS saldo
                FROM titulo t
                JOIN contrato c ON c.id = t.contrato_id
                WHERE c.id_cliente = @IdCliente
                  AND t.status = 'aberto'
            )
            SELECT CURRENT_DATE::timestamp AS "DataReferencia",
                   COALESCE(SUM(saldo) FILTER (
                       WHERE vencimento < CURRENT_DATE), 0)::bigint
                       AS "VencidosTotal",
                   (COUNT(*) FILTER (
                       WHERE vencimento < CURRENT_DATE))::int
                       AS "VencidosQuantidade",
                   COALESCE(SUM(saldo) FILTER (
                       WHERE vencimento >= CURRENT_DATE
                         AND vencimento <= CURRENT_DATE + 30), 0)::bigint
                       AS "ProximosTotal",
                   (COUNT(*) FILTER (
                       WHERE vencimento >= CURRENT_DATE
                         AND vencimento <= CURRENT_DATE + 30))::int
                       AS "ProximosQuantidade",
                   CURRENT_DATE::timestamp AS "ProximosInicio",
                   (CURRENT_DATE + 30)::timestamp AS "ProximosFim",
                   COALESCE(SUM(saldo) FILTER (
                       WHERE vencimento >= date_trunc('month', CURRENT_DATE)
                                           + INTERVAL '1 month'
                         AND vencimento < date_trunc('month', CURRENT_DATE)
                                           + INTERVAL '2 months'), 0)::bigint
                       AS "MesSeguinteTotal",
                   (COUNT(*) FILTER (
                       WHERE vencimento >= date_trunc('month', CURRENT_DATE)
                                           + INTERVAL '1 month'
                         AND vencimento < date_trunc('month', CURRENT_DATE)
                                           + INTERVAL '2 months'))::int
                       AS "MesSeguinteQuantidade",
                   (date_trunc('month', CURRENT_DATE)
                       + INTERVAL '1 month')::timestamp
                       AS "MesSeguinteInicio",
                   (date_trunc('month', CURRENT_DATE)
                       + INTERVAL '2 months' - INTERVAL '1 day')::timestamp
                       AS "MesSeguinteFim"
            FROM abertos
            """;
        using var conn = _factory.CreateConnection();
        var linha = await conn.QuerySingleAsync<LinhaResumo>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente }, cancellationToken: ct));
        return new ResumoFinanceiroResult(
            linha.DataReferencia,
            new FaixaResumoResult(
                linha.VencidosTotal, linha.VencidosQuantidade, null, null),
            new FaixaResumoResult(
                linha.ProximosTotal, linha.ProximosQuantidade,
                linha.ProximosInicio, linha.ProximosFim),
            new FaixaResumoResult(
                linha.MesSeguinteTotal, linha.MesSeguinteQuantidade,
                linha.MesSeguinteInicio, linha.MesSeguinteFim));
    }

    // Público porque o Dapper materializa por reflexão de outro
    // assembly — tipo privado aninhado não é acessível a ele.
    public sealed record LinhaResumo(
        DateTime DataReferencia,
        long VencidosTotal,
        int VencidosQuantidade,
        long ProximosTotal,
        int ProximosQuantidade,
        DateTime ProximosInicio,
        DateTime ProximosFim,
        long MesSeguinteTotal,
        int MesSeguinteQuantidade,
        DateTime MesSeguinteInicio,
        DateTime MesSeguinteFim);

    public async Task InserirTituloAsync(
        IDbConnection connection, IDbTransaction transaction,
        Titulo titulo, CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO titulo
                (id, contrato_id, numero, tipo, valor_centavos,
                 vencimento, status, periodo_inicio, periodo_fim,
                 quantidade_fotografada, preco_unitario_centavos,
                 meses_fotografados, desconto_percentual, criado_em)
            VALUES
                (@Id, @ContratoId, @Numero, @Tipo, @ValorCentavos,
                 @Vencimento, @Status, @PeriodoInicio, @PeriodoFim,
                 @QuantidadeFotografada, @PrecoUnitarioCentavos,
                 @MesesFotografados, @DescontoPercentual, @CriadoEm)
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

    public async Task InserirEventoTrilhaTituloAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid tituloId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO evento_trilha
                (contrato_id, titulo_id, tipo_evento, descricao, ator,
                 ator_usuario_id, dados_depois)
            VALUES
                (@ContratoId, @TituloId, @TipoEvento, @Descricao, 'vendedor',
                 @AtorUsuarioId, @DadosDepois::jsonb)
            """;
        await connection.ExecuteAsync(new CommandDefinition(sql,
            new
            {
                ContratoId = contratoId, TituloId = tituloId,
                TipoEvento = tipoEvento, Descricao = descricao,
                AtorUsuarioId = atorUsuarioId,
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
               b.criado_em           AS "CriadoEm"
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
        return await conn.QueryFirstOrDefaultAsync<TituloResult>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente, TituloId = tituloId },
                cancellationToken: ct));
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

    public async Task<Guid> InserirBaixaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string tipo, long valorCentavos,
        DateTime dataBaixa, string? formaRecebimento, string origem,
        string? observacao, Guid? registradoPor, Guid? estornoDeId,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO baixa
                (titulo_id, tipo, valor_centavos, data_baixa, origem,
                 forma_recebimento, observacao, registrado_por,
                 estorno_de_id)
            VALUES
                (@TituloId, @Tipo, @ValorCentavos, @DataBaixa, @Origem,
                 @FormaRecebimento, @Observacao, @RegistradoPor,
                 @EstornoDeId)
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
                    },
                    transaction: transaction, cancellationToken: ct));
        }
        catch (PostgresException ex) when (ex.SqlState == "P0001")
        {
            // Trigger de saldo da V012: excesso, estorno acima do
            // baixado ou título cancelado (decisão D5).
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

    public async Task<IReadOnlyList<Domain.ValueObjects.TituloQuitado>>
        ListarTitulosQuitadosAsync(
            IDbConnection connection, IDbTransaction transaction,
            Guid contratoId, CancellationToken ct = default)
    {
        // Quitado = status baixado mantido pela trigger. A data da
        // quitação é a data da baixa que completou o valor: a
        // maior data_baixa entre as baixas do título (estorno que
        // reabre tira o título da lista pelo status).
        const string sql = """
            SELECT COALESCE(t.meses_fotografados, 1) AS "MesesFotografados",
                   (SELECT MAX(b.data_baixa)::timestamp
                      FROM baixa b
                     WHERE b.titulo_id = t.id AND b.tipo = 'baixa')
                       AS "DataQuitacao"
            FROM titulo t
            WHERE t.contrato_id = @ContratoId
              AND t.tipo = 'periodo'
              AND t.status = 'baixado'
            ORDER BY t.numero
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
        const string sql = """
            SELECT EXISTS (SELECT 1 FROM titulo WHERE contrato_id = @ContratoId)
               AND NOT EXISTS (SELECT 1 FROM titulo
                                WHERE contrato_id = @ContratoId
                                  AND status <> 'baixado')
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
