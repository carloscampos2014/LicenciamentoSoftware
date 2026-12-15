using System.Data;
using Dapper;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Infrastructure.Persistence.Repositories;

/// <summary>
/// Fila de conciliação manual e crédito do contrato
/// (Fase 4, tarefa 4.7, decisões G5/G6, ponto A6).
/// Toda leitura filtra pelo vendedor; toda escrita
/// participa da transação de quem chama. A resolução
/// só marca item ainda pendente — a condição no
/// UPDATE fecha a corrida entre duas resoluções do
/// mesmo fato.
/// </summary>
public sealed class FilaConciliacaoRepository(
    DbConnectionFactory factory)
    : IFilaConciliacaoRepository
{
    private readonly DbConnectionFactory _factory = factory;

    // Público porque o Dapper materializa por reflexão
    // de outro assembly — tipo privado aninhado não é
    // acessível a ele (mesmo padrão do
    // ContratoRepository).
    public sealed record LinhaItemFila(
        Guid Id,
        Guid ContratoId,
        Guid TituloId,
        int TituloNumero,
        string ClienteNome,
        string? AplicativoTitulo,
        string Motivo,
        string Estado,
        string Ambiente,
        long? ValorEsperadoCentavos,
        long? ValorPagoCentavos,
        string? IdTransacaoProvedor,
        DateTime CriadoEm,
        string? Resolucao,
        string? ResolucaoMotivo,
        DateTime? ResolvidoEm,
        Guid? BaixaId);

    private const string SqlColunasItem = """
        f.id                        AS "Id",
        f.contrato_id               AS "ContratoId",
        f.titulo_id                 AS "TituloId",
        t.numero                    AS "TituloNumero",
        c.cliente_nome              AS "ClienteNome",
        a.titulo                    AS "AplicativoTitulo",
        f.motivo                    AS "Motivo",
        f.estado                    AS "Estado",
        f.ambiente                  AS "Ambiente",
        f.valor_esperado_centavos   AS "ValorEsperadoCentavos",
        f.valor_pago_centavos       AS "ValorPagoCentavos",
        f.id_transacao_provedor     AS "IdTransacaoProvedor",
        f.criado_em                 AS "CriadoEm",
        f.resolucao                 AS "Resolucao",
        f.resolucao_motivo          AS "ResolucaoMotivo",
        f.resolvido_em              AS "ResolvidoEm",
        f.baixa_id                  AS "BaixaId"
        """;

    private const string SqlFromItem = """
        FROM fila_conciliacao f
        JOIN contrato c ON c.id = f.contrato_id
        JOIN titulo t   ON t.id = f.titulo_id
        JOIN licenca l  ON l.id = c.licenca_id
        LEFT JOIN aplicacao a ON a.id = l.id_aplicativo
        """;

    private static ItemFilaConciliacaoResult ParaResultado(
        LinhaItemFila linha) => new(
        linha.Id, linha.ContratoId, linha.TituloId,
        linha.TituloNumero, linha.ClienteNome,
        linha.AplicativoTitulo, linha.Motivo, linha.Estado,
        linha.Ambiente, linha.ValorEsperadoCentavos,
        linha.ValorPagoCentavos, linha.IdTransacaoProvedor,
        linha.CriadoEm, linha.Resolucao,
        linha.ResolucaoMotivo, linha.ResolvidoEm,
        AcoesPossiveis: [], BaixaId: linha.BaixaId);

    public async Task<IReadOnlyList<ItemFilaConciliacaoResult>>
        ListarAsync(
            Guid idCliente, string estado,
            CancellationToken ct = default)
    {
        // Filtro de estado montado como cláusula
        // condicional — parâmetro nulo com cast no
        // predicado não entra (padrão do projeto).
        var filtro = estado switch
        {
            "pendente" => "AND f.estado = 'pendente'\n",
            "resolvida" =>
                "AND f.estado IN ('resolvida',\n"
                + "                 'revertida_automaticamente')\n",
            _ => string.Empty,
        };
        var ordem = estado == "pendente"
            ? "ORDER BY f.criado_em, f.id"
            : "ORDER BY f.criado_em DESC, f.id DESC";
        var sql = "SELECT " + SqlColunasItem + "\n"
            + SqlFromItem + "\n"
            + "WHERE f.id_cliente = @IdCliente\n"
            + filtro
            + ordem;
        using var conn = _factory.CreateConnection();
        var linhas = await conn.QueryAsync<LinhaItemFila>(
            new CommandDefinition(sql,
                new { IdCliente = idCliente },
                cancellationToken: ct));
        return linhas.Select(ParaResultado).AsList();
    }

    public async Task<ItemFilaConciliacaoResult?> BuscarAsync(
        Guid idCliente, Guid itemId,
        CancellationToken ct = default)
    {
        var sql = "SELECT " + SqlColunasItem + "\n"
            + SqlFromItem + "\n"
            + "WHERE f.id_cliente = @IdCliente\n"
            + "  AND f.id = @ItemId\n"
            + "LIMIT 1";
        using var conn = _factory.CreateConnection();
        var linha = await conn
            .QueryFirstOrDefaultAsync<LinhaItemFila>(
                new CommandDefinition(sql,
                    new
                    {
                        IdCliente = idCliente,
                        ItemId = itemId,
                    },
                    cancellationToken: ct));
        return linha is null ? null : ParaResultado(linha);
    }

    public async Task<ItemFilaConciliacaoResult?> TravarAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, Guid itemId,
        CancellationToken ct = default)
    {
        var sql = "SELECT " + SqlColunasItem + "\n"
            + SqlFromItem + "\n"
            + "WHERE f.id_cliente = @IdCliente\n"
            + "  AND f.id = @ItemId\n"
            + "FOR UPDATE OF f";
        var linha = await connection
            .QueryFirstOrDefaultAsync<LinhaItemFila>(
                new CommandDefinition(sql,
                    new
                    {
                        IdCliente = idCliente,
                        ItemId = itemId,
                    },
                    transaction: transaction,
                    cancellationToken: ct));
        return linha is null ? null : ParaResultado(linha);
    }

    public async Task<bool> MarcarResolvidoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid itemId, string resolucao, string motivo,
        Guid? resolvidoPor, Guid? tituloResolucaoId,
        Guid? baixaResolucaoId,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE fila_conciliacao
            SET estado = 'resolvida',
                resolucao = @Resolucao,
                resolucao_motivo = @Motivo,
                resolvido_por = @ResolvidoPor,
                titulo_resolucao_id = @TituloResolucaoId,
                baixa_resolucao_id = @BaixaResolucaoId,
                resolvido_em = now()
            WHERE id = @ItemId AND estado = 'pendente'
            """;
        var afetados = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    ItemId = itemId,
                    Resolucao = resolucao,
                    Motivo = motivo,
                    ResolvidoPor = resolvidoPor,
                    TituloResolucaoId = tituloResolucaoId,
                    BaixaResolucaoId = baixaResolucaoId,
                },
                transaction: transaction,
                cancellationToken: ct));
        return afetados == 1;
    }

    public async Task<Guid> InserirCreditoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, Guid contratoId, Guid itemId,
        long valorCentavos, string? idTransacaoProvedor,
        Guid? criadoPor,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO credito_contrato
                (id_cliente, contrato_id,
                 fila_conciliacao_id, valor_centavos,
                 id_transacao_provedor, criado_por)
            VALUES
                (@IdCliente, @ContratoId, @ItemId,
                 @ValorCentavos, @IdTransacaoProvedor,
                 @CriadoPor)
            RETURNING id
            """;
        return await connection.ExecuteScalarAsync<Guid>(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    ContratoId = contratoId,
                    ItemId = itemId,
                    ValorCentavos = valorCentavos,
                    IdTransacaoProvedor =
                        idTransacaoProvedor,
                    CriadoPor = criadoPor,
                },
                transaction: transaction,
                cancellationToken: ct));
    }

    public async Task<IReadOnlyList<CreditoContratoResult>>
        TravarCreditosPendentesAsync(
            IDbConnection connection,
            IDbTransaction transaction,
            Guid contratoId,
            CancellationToken ct = default)
    {
        const string sql = """
            SELECT id                   AS "Id",
                   contrato_id          AS "ContratoId",
                   fila_conciliacao_id  AS "FilaConciliacaoId",
                   valor_centavos       AS "ValorCentavos",
                   valor_aplicado_centavos
                                        AS "ValorAplicadoCentavos",
                   estado               AS "Estado",
                   id_transacao_provedor
                                        AS "IdTransacaoProvedor"
            FROM credito_contrato
            WHERE contrato_id = @ContratoId
              AND estado = 'pendente'
            ORDER BY criado_em, id
            FOR UPDATE
            """;
        var creditos = await connection
            .QueryAsync<CreditoContratoResult>(
                new CommandDefinition(sql,
                    new { ContratoId = contratoId },
                    transaction: transaction,
                    cancellationToken: ct));
        return creditos.AsList();
    }

    public async Task RegistrarAplicacaoCreditoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid creditoId, long valorAplicadoCentavos,
        Guid tituloAplicadoId, Guid baixaAplicacaoId,
        CancellationToken ct = default)
    {
        // Aplicado por completo fecha o crédito;
        // excedente continua pendente no mesmo contrato
        // para o título seguinte (A6) — a conta fecha
        // no banco, sem saldo livre reutilizável fora
        // do contrato.
        const string sql = """
            UPDATE credito_contrato
            SET valor_aplicado_centavos =
                    valor_aplicado_centavos
                    + @ValorAplicadoCentavos,
                estado = CASE
                    WHEN valor_aplicado_centavos
                         + @ValorAplicadoCentavos
                         >= valor_centavos
                    THEN 'aplicado'
                    ELSE 'pendente' END,
                titulo_aplicado_id = @TituloAplicadoId,
                baixa_aplicacao_id = @BaixaAplicacaoId,
                aplicado_em = CASE
                    WHEN valor_aplicado_centavos
                         + @ValorAplicadoCentavos
                         >= valor_centavos
                    THEN now()
                    ELSE aplicado_em END
            WHERE id = @CreditoId AND estado = 'pendente'
            """;
        await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    CreditoId = creditoId,
                    ValorAplicadoCentavos =
                        valorAplicadoCentavos,
                    TituloAplicadoId = tituloAplicadoId,
                    BaixaAplicacaoId = baixaAplicacaoId,
                },
                transaction: transaction,
                cancellationToken: ct));
    }
}
