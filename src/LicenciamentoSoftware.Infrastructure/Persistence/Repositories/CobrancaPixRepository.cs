using System.Data;
using Dapper;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;

namespace LicenciamentoSoftware.Infrastructure.Persistence.Repositories;

/// <summary>
/// Cobranças Pix do vendedor (Fase 4, tarefa 4.3,
/// decisões G1/G2/G7). Toda consulta filtra pelo
/// vendedor — cobrança de um nunca aparece nem é
/// usada para outro. A unicidade (título, fatura,
/// referência) no banco é a trava contra duplicar:
/// inserir de novo devolve a linha existente.
/// </summary>
public sealed class CobrancaPixRepository(
    DbConnectionFactory factory)
    : ICobrancaPixRepository
{
    private readonly DbConnectionFactory _factory = factory;

    private const string SqlColunas = """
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

    public async Task<LinhaCobrancaPix?> BuscarPorFaturaAsync(
        Guid idCliente, Guid faturaId,
        CancellationToken ct = default)
    {
        var sql = "SELECT " + SqlColunas + "\n"
            + "FROM cobranca_pix\n"
            + "WHERE id_cliente = @IdCliente\n"
            + "  AND fatura_id = @FaturaId";
        using var conn = _factory.CreateConnection();
        return await conn
            .QueryFirstOrDefaultAsync<LinhaCobrancaPix>(
                new CommandDefinition(sql,
                    new
                    {
                        IdCliente = idCliente,
                        FaturaId = faturaId,
                    },
                    cancellationToken: ct));
    }

    public async Task<LinhaCobrancaPix?> BuscarPorTituloAsync(
        Guid idCliente, Guid tituloId,
        CancellationToken ct = default)
    {
        var sql = "SELECT " + SqlColunas + "\n"
            + "FROM cobranca_pix\n"
            + "WHERE id_cliente = @IdCliente\n"
            + "  AND titulo_id = @TituloId";
        using var conn = _factory.CreateConnection();
        return await conn
            .QueryFirstOrDefaultAsync<LinhaCobrancaPix>(
                new CommandDefinition(sql,
                    new
                    {
                        IdCliente = idCliente,
                        TituloId = tituloId,
                    },
                    cancellationToken: ct));
    }

    public async Task<LinhaCobrancaPix> InserirPendenteAsync(
        IDbConnection connection, IDbTransaction transaction,
        LinhaCobrancaPix nova,
        CancellationToken ct = default)
    {
        const string sqlInserir = """
            INSERT INTO cobranca_pix
                (id, id_cliente, contrato_id, titulo_id,
                 fatura_id, ambiente, referencia, txid,
                 valor_centavos, valor_principal_centavos,
                 valor_multa_centavos, valor_juros_centavos,
                 validade_ate, estado)
            VALUES
                (@Id, @IdCliente, @ContratoId, @TituloId,
                 @FaturaId, @Ambiente, @Referencia, @Txid,
                 @ValorCentavos, @ValorPrincipalCentavos,
                 @ValorMultaCentavos, @ValorJurosCentavos,
                 @ValidadeAte, 'pendente')
            ON CONFLICT (titulo_id) DO NOTHING
            RETURNING id
            """;
        var inserida = await connection
            .QueryFirstOrDefaultAsync<Guid?>(
                new CommandDefinition(sqlInserir,
                    new
                    {
                        nova.Id,
                        nova.IdCliente,
                        nova.ContratoId,
                        nova.TituloId,
                        nova.FaturaId,
                        nova.Ambiente,
                        nova.Referencia,
                        nova.Txid,
                        nova.ValorCentavos,
                        nova.ValorPrincipalCentavos,
                        nova.ValorMultaCentavos,
                        nova.ValorJurosCentavos,
                        nova.ValidadeAte,
                    },
                    transaction: transaction,
                    cancellationToken: ct));

        var sqlBuscar = "SELECT " + SqlColunas + "\n"
            + "FROM cobranca_pix\n"
            + "WHERE titulo_id = @TituloId";
        var linha = await connection
            .QueryFirstOrDefaultAsync<LinhaCobrancaPix>(
                new CommandDefinition(sqlBuscar,
                    new { nova.TituloId },
                    transaction: transaction,
                    cancellationToken: ct));
        _ = inserida;
        return linha ?? throw new InvalidOperationException(
            "Cobrança Pix não encontrada após a inserção.");
    }

    public async Task<bool> AtualizarPendenteAsync(
        IDbConnection connection, IDbTransaction transaction,
        LinhaCobrancaPix atualizada,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE cobranca_pix
            SET ambiente = @Ambiente,
                valor_centavos = @ValorCentavos,
                valor_principal_centavos =
                    @ValorPrincipalCentavos,
                valor_multa_centavos = @ValorMultaCentavos,
                valor_juros_centavos = @ValorJurosCentavos,
                validade_ate = @ValidadeAte,
                atualizado_em = now()
            WHERE id = @Id
              AND estado = 'pendente'
              AND id_provedor IS NULL
            """;
        var afetadas = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    atualizada.Id,
                    atualizada.Ambiente,
                    atualizada.ValorCentavos,
                    atualizada.ValorPrincipalCentavos,
                    atualizada.ValorMultaCentavos,
                    atualizada.ValorJurosCentavos,
                    atualizada.ValidadeAte,
                },
                transaction: transaction,
                cancellationToken: ct));
        return afetadas > 0;
    }

    public async Task<bool> ConcluirCriacaoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaId, string idProvedor,
        string? copiaECola, string? statusProvedor,
        string? detalheStatusProvedor,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE cobranca_pix
            SET id_provedor = @IdProvedor,
                copia_e_cola = @CopiaECola,
                status_provedor = @StatusProvedor,
                detalhe_status_provedor =
                    @DetalheStatusProvedor,
                tentativas = tentativas + 1,
                ultima_tentativa_em = now(),
                ultimo_erro_tipo = NULL,
                ultimo_erro_mensagem = NULL,
                atualizado_em = now()
            WHERE id = @Id
              AND estado = 'pendente'
              AND id_provedor IS NULL
            """;
        var afetadas = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    Id = cobrancaId,
                    IdProvedor = idProvedor,
                    CopiaECola = copiaECola,
                    StatusProvedor = statusProvedor,
                    DetalheStatusProvedor =
                        detalheStatusProvedor,
                },
                transaction: transaction,
                cancellationToken: ct));
        return afetadas > 0;
    }

    public async Task RegistrarFalhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaId, string erroTipo, string erroMensagem,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE cobranca_pix
            SET tentativas = tentativas + 1,
                ultima_tentativa_em = now(),
                ultimo_erro_tipo = @ErroTipo,
                ultimo_erro_mensagem = @ErroMensagem,
                atualizado_em = now()
            WHERE id = @Id
            """;
        await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    Id = cobrancaId,
                    ErroTipo = erroTipo,
                    ErroMensagem = erroMensagem,
                },
                transaction: transaction,
                cancellationToken: ct));
    }

    public async Task<bool> EncerrarAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid cobrancaId, string estadoFinal,
        string? statusProvedor,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE cobranca_pix
            SET estado = @EstadoFinal,
                status_provedor = COALESCE(
                    @StatusProvedor, status_provedor),
                encerrada_em = now(),
                atualizado_em = now()
            WHERE id = @Id
              AND estado = 'pendente'
            """;
        var afetadas = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    Id = cobrancaId,
                    EstadoFinal = estadoFinal,
                    StatusProvedor = statusProvedor,
                },
                transaction: transaction,
                cancellationToken: ct));
        return afetadas > 0;
    }

    public async Task<IReadOnlyList<CandidataCobrancaPix>>
        ListarCandidatasAsync(
            DateTime dataReferencia, Guid? depoisDeFaturaId,
            int tamanhoLote,
            CancellationToken ct = default)
    {
        // Criar o que falta (título aberto, não
        // vencido, credencial no ambiente ativo) e
        // sincronizar a pendente cujo título venceu ou
        // fechou (G1/G2). Módulo desligado não entra.
        var sql = """
            SELECT f.id_cliente AS "IdCliente",
                   f.id AS "FaturaId"
            FROM fatura f
            JOIN titulo t ON t.id = f.titulo_id
            JOIN contrato c ON c.id = f.contrato_id
            JOIN cliente cl ON cl.id = f.id_cliente
            LEFT JOIN cobranca_pix cp
                   ON cp.fatura_id = f.id
            WHERE cl.modulo_financeiro_ativo
              AND (
                (t.status = 'aberto'
                 AND c.status <> 'cancelado'
                 AND t.vencimento >= @DataReferencia
                 AND cl.ambiente_provedor_pix_ativo
                     IS NOT NULL
                 AND EXISTS (
                     SELECT 1 FROM credencial_provedor cr
                     WHERE cr.id_cliente = f.id_cliente
                       AND cr.ambiente =
                           cl.ambiente_provedor_pix_ativo)
                 AND (cp.id IS NULL
                      OR (cp.estado = 'pendente'
                          AND cp.copia_e_cola IS NULL)))
                OR
                (cp.estado = 'pendente'
                 AND (t.status <> 'aberto'
                      OR c.status = 'cancelado'
                      OR t.vencimento < @DataReferencia))
              )
            """;
        if (depoisDeFaturaId is not null)
            sql += "\n  AND f.id > @DepoisDeFaturaId";
        sql += "\nORDER BY f.id\nLIMIT @TamanhoLote";

        var parametros = new DynamicParameters();
        parametros.Add(
            "DataReferencia", dataReferencia.Date);
        parametros.Add("TamanhoLote", tamanhoLote);
        if (depoisDeFaturaId is not null)
            parametros.Add(
                "DepoisDeFaturaId", depoisDeFaturaId.Value);

        using var conn = _factory.CreateConnection();
        var linhas = await conn
            .QueryAsync<CandidataCobrancaPix>(
                new CommandDefinition(sql, parametros,
                    cancellationToken: ct));
        return linhas.AsList();
    }

    public async Task<IReadOnlyList<LinhaCobrancaPix>>
        ListarParaConferenciaAsync(
            DateTime dataReferencia,
            Guid? depoisDeCobrancaId,
            int tamanhoLote,
            CancellationToken ct = default)
    {
        // Conferência periódica (4.6, G4): janelas
        // recentes com id no provedor. Pendente procura
        // pagamento sem webhook e expiração (G1);
        // expirada/cancelada procura pagamento após o
        // encerramento só enquanto o fato não está na
        // fila (senão consultaria todo dia à toa);
        // paga/divergente procura estorno (G6) por 90
        // dias da última atualização. Estornada não
        // volta: o estorno já reverteu (4.5).
        var sql = "SELECT " + SqlColunas + "\n"
            + """
            FROM cobranca_pix cp
            WHERE cp.id_provedor IS NOT NULL
              AND (
                (cp.estado = 'pendente'
                 AND cp.validade_ate >=
                     @DataReferencia - INTERVAL '30 days')
                OR
                (cp.estado IN ('expirada', 'cancelada')
                 AND cp.validade_ate >=
                     @DataReferencia - INTERVAL '30 days'
                 AND NOT EXISTS (
                     SELECT 1 FROM fila_conciliacao fc
                     WHERE fc.cobranca_pix_id = cp.id
                       AND fc.motivo =
                           'paga_apos_encerramento'))
                OR
                (cp.estado IN ('paga', 'divergente')
                 AND cp.atualizado_em >=
                     @DataReferencia - INTERVAL '90 days')
              )
            """;
        if (depoisDeCobrancaId is not null)
            sql += "\n  AND cp.id > @DepoisDeCobrancaId";
        sql += "\nORDER BY cp.id\nLIMIT @TamanhoLote";

        var parametros = new DynamicParameters();
        parametros.Add(
            "DataReferencia", dataReferencia.Date);
        parametros.Add("TamanhoLote", tamanhoLote);
        if (depoisDeCobrancaId is not null)
            parametros.Add(
                "DepoisDeCobrancaId",
                depoisDeCobrancaId.Value);

        using var conn = _factory.CreateConnection();
        var linhas = await conn
            .QueryAsync<LinhaCobrancaPix>(
                new CommandDefinition(sql, parametros,
                    cancellationToken: ct));
        return linhas.AsList();
    }
}
