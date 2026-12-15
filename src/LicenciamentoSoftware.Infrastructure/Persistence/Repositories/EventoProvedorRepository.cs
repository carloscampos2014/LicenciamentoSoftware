using System.Data;
using Dapper;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;

namespace LicenciamentoSoftware.Infrastructure.Persistence.Repositories;

/// <summary>
/// Eventos de webhook do provedor Pix (Fase 4,
/// tarefa 4.4, decisão G4). A busca por id do
/// recurso é a única leitura sem filtro de vendedor
/// do módulo: o webhook não tem sessão, e quem
/// autentica é a assinatura validada no serviço com
/// o segredo do dono encontrado aqui. A chave única
/// do evento é a trava contra duplicar no banco.
/// </summary>
public sealed class EventoProvedorRepository(
    DbConnectionFactory factory)
    : IEventoProvedorRepository
{
    private readonly DbConnectionFactory _factory = factory;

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

    public async Task<IReadOnlyList<LinhaCobrancaPix>>
        BuscarCobrancasPorIdProvedorAsync(
            string provedor, string idProvedor,
            CancellationToken ct = default)
    {
        var sql = "SELECT " + SqlColunasCobranca + "\n"
            + "FROM cobranca_pix\n"
            + "WHERE provedor = @Provedor\n"
            + "  AND id_provedor = @IdProvedor\n"
            + "ORDER BY criado_em, id";
        using var conn = _factory.CreateConnection();
        var linhas = await conn
            .QueryAsync<LinhaCobrancaPix>(
                new CommandDefinition(sql,
                    new
                    {
                        Provedor = provedor,
                        IdProvedor = idProvedor,
                    },
                    cancellationToken: ct));
        return linhas.AsList();
    }

    public async Task<bool> EventoJaProcessadoAsync(
        string chaveEvento,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM evento_provedor
                WHERE chave_evento = @ChaveEvento
                  AND resultado <> 'consulta_falhou')
            """;
        using var conn = _factory.CreateConnection();
        return await conn.QuerySingleAsync<bool>(
            new CommandDefinition(sql,
                new { ChaveEvento = chaveEvento },
                cancellationToken: ct));
    }

    public async Task<ResultadoInsercaoEventoProvedor>
        InserirEventoAsync(
            IDbConnection connection,
            IDbTransaction transaction,
            NovoEventoProvedor evento,
            CancellationToken ct = default)
    {
        // Chave repetida: só reprocessa sobre a
        // tentativa cuja consulta ao provedor falhou
        // (a reentrega conclui o mesmo evento). Evento
        // já concluído não é tocado — duplicado.
        const string sql = """
            INSERT INTO evento_provedor
                (id, provedor, chave_evento,
                 id_evento_provedor, id_recurso_provedor,
                 tipo, assinatura_valida, id_cliente,
                 cobranca_pix_id, ambiente,
                 estado_provedor,
                 valor_cobranca_provedor_centavos,
                 valor_pago_centavos,
                 id_transacao_provedor, resultado, motivo)
            VALUES
                (@Id, @Provedor, @ChaveEvento,
                 @IdEventoProvedor, @IdRecursoProvedor,
                 @Tipo, @AssinaturaValida, @IdCliente,
                 @CobrancaPixId, @Ambiente,
                 @EstadoProvedor,
                 @ValorCobrancaProvedorCentavos,
                 @ValorPagoCentavos,
                 @IdTransacaoProvedor, @Resultado, @Motivo)
            ON CONFLICT (chave_evento) DO UPDATE
            SET id_evento_provedor =
                    EXCLUDED.id_evento_provedor,
                id_recurso_provedor =
                    EXCLUDED.id_recurso_provedor,
                tipo = EXCLUDED.tipo,
                assinatura_valida =
                    EXCLUDED.assinatura_valida,
                id_cliente = EXCLUDED.id_cliente,
                cobranca_pix_id = EXCLUDED.cobranca_pix_id,
                ambiente = EXCLUDED.ambiente,
                estado_provedor = EXCLUDED.estado_provedor,
                valor_cobranca_provedor_centavos =
                    EXCLUDED.valor_cobranca_provedor_centavos,
                valor_pago_centavos =
                    EXCLUDED.valor_pago_centavos,
                id_transacao_provedor =
                    EXCLUDED.id_transacao_provedor,
                resultado = EXCLUDED.resultado,
                motivo = EXCLUDED.motivo,
                processado_em = now()
            WHERE evento_provedor.resultado =
                'consulta_falhou'
            RETURNING id AS "Id", (xmax = 0) AS "Inserido"
            """;
        var linha = await connection
            .QueryFirstOrDefaultAsync<LinhaInsercaoEvento>(
                new CommandDefinition(sql,
                    new
                    {
                        evento.Id,
                        evento.Provedor,
                        evento.ChaveEvento,
                        evento.IdEventoProvedor,
                        evento.IdRecursoProvedor,
                        evento.Tipo,
                        evento.AssinaturaValida,
                        evento.IdCliente,
                        evento.CobrancaPixId,
                        evento.Ambiente,
                        evento.EstadoProvedor,
                        evento.ValorCobrancaProvedorCentavos,
                        evento.ValorPagoCentavos,
                        evento.IdTransacaoProvedor,
                        evento.Resultado,
                        evento.Motivo,
                    },
                    transaction: transaction,
                    cancellationToken: ct));
        if (linha is null)
        {
            return new ResultadoInsercaoEventoProvedor(
                InsercaoEventoProvedor.Duplicado, evento.Id);
        }
        return new ResultadoInsercaoEventoProvedor(
            linha.Inserido
                ? InsercaoEventoProvedor.Inserido
                : InsercaoEventoProvedor.Reprocessado,
            linha.Id);
    }

    // Público porque o Dapper materializa por reflexão
    // de outro assembly — tipo privado aninhado não é
    // acessível a ele.
    public sealed record LinhaInsercaoEvento(
        Guid Id, bool Inserido);

    public async Task AtualizarResultadoEventoAsync(
        IDbConnection connection,
        IDbTransaction transaction,
        Guid eventoId, string resultado, string? motivo,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE evento_provedor
            SET resultado = @Resultado,
                motivo = @Motivo,
                processado_em = now()
            WHERE id = @Id
            """;
        await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    Id = eventoId,
                    Resultado = resultado,
                    Motivo = motivo,
                },
                transaction: transaction,
                cancellationToken: ct));
    }

    public async Task<bool> AtualizarEstadoCobrancaAsync(
        IDbConnection connection,
        IDbTransaction transaction,
        Guid cobrancaPixId, string novoEstado,
        string? statusProvedor,
        string? detalheStatusProvedor,
        CancellationToken ct = default)
    {
        // Só avança a partir de pendente: webhook fora
        // de ordem não regride cobrança encerrada.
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
              AND estado = 'pendente'
              AND @NovoEstado IN
                  ('paga', 'expirada', 'cancelada')
            """;
        var afetadas = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    Id = cobrancaPixId,
                    NovoEstado = novoEstado,
                    StatusProvedor = statusProvedor,
                    DetalheStatusProvedor =
                        detalheStatusProvedor,
                },
                transaction: transaction,
                cancellationToken: ct));
        return afetadas > 0;
    }

    public async Task MarcarUltimoWebhookAsync(
        IDbConnection connection,
        IDbTransaction transaction,
        Guid idCliente,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE cliente
            SET ultimo_webhook_provedor_em = now()
            WHERE id = @IdCliente
            """;
        await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new { IdCliente = idCliente },
                transaction: transaction,
                cancellationToken: ct));
    }
}
