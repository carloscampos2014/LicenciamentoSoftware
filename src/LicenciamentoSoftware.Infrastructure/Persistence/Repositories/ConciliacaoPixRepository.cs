using System.Data;
using Dapper;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Infrastructure.Persistence.Repositories;

/// <summary>
/// Persistência da conciliação Pix (Fase 4, tarefa
/// 4.5, decisões G5/G6/G7). Tudo dentro da transação
/// de quem chama — webhook hoje, conferência na 4.6 —
/// para evento, baixa/estorno, fila e estado da
/// cobrança gravarem juntos. A trava da linha da
/// cobrança serializa entregas simultâneas do mesmo
/// pagamento; o índice único da fila barra o mesmo
/// fato entrar duas vezes.
/// </summary>
public sealed class ConciliacaoPixRepository
    : IConciliacaoPixRepository
{
    // Mesmas colunas da LinhaCobrancaPix que o
    // CobrancaPixRepository lê (tarefa 4.3).
    private const string SqlColunasCobranca = """
        id AS "Id",
        id_cliente AS "IdCliente",
        contrato_id AS "ContratoId",
        titulo_id AS "TituloId",
        fatura_id AS "FaturaId",
        ambiente AS "Ambiente",
        referencia AS "Referencia",
        txid AS "Txid",
        id_provedor AS "IdProvedor",
        valor_centavos AS "ValorCentavos",
        valor_principal_centavos AS "ValorPrincipalCentavos",
        valor_multa_centavos AS "ValorMultaCentavos",
        valor_juros_centavos AS "ValorJurosCentavos",
        copia_e_cola AS "CopiaECola",
        validade_ate AS "ValidadeAte",
        estado AS "Estado",
        status_provedor AS "StatusProvedor",
        tentativas AS "Tentativas",
        ultimo_erro_tipo AS "UltimoErroTipo",
        ultimo_erro_mensagem AS "UltimoErroMensagem",
        criado_em AS "CriadoEm",
        atualizado_em AS "AtualizadoEm"
        """;

    // Mesmas colunas da BaixaResult que o
    // ContratoRepository lê, com a transação do
    // provedor e a diferença absorvida (4.5).
    private const string SqlColunasBaixa = """
        b.id                  AS "Id",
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
        """;

    public async Task<LinhaCobrancaPix?> TravarCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaPixId, CancellationToken ct = default)
    {
        var sql = "SELECT " + SqlColunasCobranca + "\n"
            + "FROM cobranca_pix\n"
            + "WHERE id = @Id\n"
            + "FOR UPDATE";
        return await connection
            .QueryFirstOrDefaultAsync<LinhaCobrancaPix>(
                new CommandDefinition(sql,
                    new { Id = cobrancaPixId },
                    transaction: transaction,
                    cancellationToken: ct));
    }

    public async Task<BaixaResult?>
        BuscarBaixaPorTransacaoAsync(
            IDbConnection connection,
            IDbTransaction transaction,
            Guid tituloId, string idTransacaoProvedor,
            CancellationToken ct = default)
    {
        var sql = "SELECT " + SqlColunasBaixa + "\n"
            + "FROM baixa b\n"
            + "JOIN titulo t ON t.id = b.titulo_id\n"
            + "WHERE b.titulo_id = @TituloId\n"
            + "  AND b.tipo = 'baixa'\n"
            + "  AND b.id_transacao_provedor =\n"
            + "      @IdTransacaoProvedor\n"
            + "ORDER BY b.criado_em, b.id\n"
            + "LIMIT 1";
        return await connection
            .QueryFirstOrDefaultAsync<BaixaResult>(
                new CommandDefinition(sql,
                    new
                    {
                        TituloId = tituloId,
                        IdTransacaoProvedor =
                            idTransacaoProvedor,
                    },
                    transaction: transaction,
                    cancellationToken: ct));
    }

    public async Task<BaixaResult?> BuscarEstornoDaBaixaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid baixaId, CancellationToken ct = default)
    {
        var sql = "SELECT " + SqlColunasBaixa + "\n"
            + "FROM baixa b\n"
            + "JOIN titulo t ON t.id = b.titulo_id\n"
            + "WHERE b.tipo = 'estorno'\n"
            + "  AND b.estorno_de_id = @BaixaId\n"
            + "ORDER BY b.criado_em, b.id\n"
            + "LIMIT 1";
        return await connection
            .QueryFirstOrDefaultAsync<BaixaResult>(
                new CommandDefinition(sql,
                    new { BaixaId = baixaId },
                    transaction: transaction,
                    cancellationToken: ct));
    }

    public async Task<bool> InserirItemFilaAsync(
        IDbConnection connection, IDbTransaction transaction,
        NovoItemFilaConciliacao item,
        CancellationToken ct = default)
    {
        // Mesmo fato (cobrança, motivo, transação) uma
        // vez só: ON CONFLICT sobre o índice único da
        // V029, sem duplicar item nem trilha.
        const string sql = """
            INSERT INTO fila_conciliacao
                (id, id_cliente, cobranca_pix_id,
                 contrato_id, titulo_id,
                 evento_provedor_id, provedor, ambiente,
                 motivo, estado,
                 valor_esperado_centavos,
                 valor_pago_centavos,
                 id_transacao_provedor, baixa_id)
            VALUES
                (@Id, @IdCliente, @CobrancaPixId,
                 @ContratoId, @TituloId,
                 @EventoProvedorId, @Provedor, @Ambiente,
                 @Motivo, @Estado,
                 @ValorEsperadoCentavos,
                 @ValorPagoCentavos,
                 @IdTransacaoProvedor, @BaixaId)
            ON CONFLICT (cobranca_pix_id, motivo,
                         COALESCE(id_transacao_provedor, ''))
            DO NOTHING
            """;
        var afetadas = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    item.Id,
                    item.IdCliente,
                    item.CobrancaPixId,
                    item.ContratoId,
                    item.TituloId,
                    item.EventoProvedorId,
                    item.Provedor,
                    item.Ambiente,
                    item.Motivo,
                    item.Estado,
                    item.ValorEsperadoCentavos,
                    item.ValorPagoCentavos,
                    item.IdTransacaoProvedor,
                    item.BaixaId,
                },
                transaction: transaction,
                cancellationToken: ct));
        return afetadas > 0;
    }

    public async Task<bool> AtualizarEstadoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaPixId, string novoEstado,
        IReadOnlyList<string> estadosOrigem,
        string? statusProvedor,
        string? detalheStatusProvedor,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE cobranca_pix
            SET estado = @NovoEstado,
                status_provedor = COALESCE(
                    @StatusProvedor, status_provedor),
                detalhe_status_provedor = COALESCE(
                    @DetalheStatusProvedor,
                    detalhe_status_provedor),
                encerrada_em = CASE
                    WHEN @NovoEstado IN
                        ('expirada', 'cancelada')
                    THEN now()
                    ELSE encerrada_em
                    END,
                atualizado_em = now()
            WHERE id = @Id
              AND estado = ANY(@EstadosOrigem)
            """;
        var afetadas = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    Id = cobrancaPixId,
                    NovoEstado = novoEstado,
                    EstadosOrigem = estadosOrigem.ToArray(),
                    StatusProvedor = statusProvedor,
                    DetalheStatusProvedor =
                        detalheStatusProvedor,
                },
                transaction: transaction,
                cancellationToken: ct));
        return afetadas > 0;
    }
}
