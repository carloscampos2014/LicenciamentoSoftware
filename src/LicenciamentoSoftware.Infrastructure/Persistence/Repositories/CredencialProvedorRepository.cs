using System.Data;
using Dapper;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Infrastructure.Persistence.Repositories;

/// <summary>
/// Credenciais do provedor Pix do vendedor (Fase 4,
/// tarefa 4.2, decisões G3/G7). Token e segredo só
/// existem aqui protegidos; o estado que sai para a
/// tela nunca carrega valor de credencial. Toda
/// consulta filtra pelo vendedor — credencial de um
/// nunca aparece nem é usada para outro.
/// </summary>
public sealed class CredencialProvedorRepository(
    DbConnectionFactory factory)
    : ICredencialProvedorRepository
{
    private readonly DbConnectionFactory _factory = factory;

    public string Provedor => "mercado_pago";

    public async Task<ProvedorPixStatusResult> ObterStatusAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        const string sqlCliente = """
            SELECT ambiente_provedor_pix_ativo
                       AS "AmbienteAtivo",
                   ultimo_webhook_provedor_em
                       AS "UltimoWebhookEm"
            FROM cliente
            WHERE id = @IdCliente
            """;
        const string sqlCredenciais = """
            SELECT ambiente AS "Ambiente",
                   criado_em AS "CriadoEm",
                   atualizado_em AS "AtualizadoEm",
                   conexao_testada_em AS "ConexaoTestadaEm"
            FROM credencial_provedor
            WHERE id_cliente = @IdCliente
              AND provedor = @Provedor
            """;
        using var conn = _factory.CreateConnection();
        var cliente = await conn
            .QueryFirstOrDefaultAsync<LinhaCliente>(
                new CommandDefinition(sqlCliente,
                    new { IdCliente = idCliente },
                    cancellationToken: ct));
        var linhas = (await conn.QueryAsync<LinhaEstado>(
            new CommandDefinition(sqlCredenciais,
                new
                {
                    IdCliente = idCliente,
                    Provedor = Provedor,
                },
                cancellationToken: ct))).AsList();

        return new ProvedorPixStatusResult(
            Provedor,
            cliente?.AmbienteAtivo,
            [
                EstadoDe(linhas, AmbienteProvedor.Teste),
                EstadoDe(linhas, AmbienteProvedor.Producao),
            ],
            cliente?.UltimoWebhookEm);
    }

    private static CredencialAmbienteResult EstadoDe(
        List<LinhaEstado> linhas, AmbienteProvedor ambiente)
    {
        var texto = AmbienteProvedorTexto.ParaTexto(ambiente);
        var linha = linhas.FirstOrDefault(l =>
            string.Equals(
                l.Ambiente, texto, StringComparison.Ordinal));
        return new CredencialAmbienteResult(
            texto,
            linha is not null,
            linha?.CriadoEm,
            linha?.AtualizadoEm,
            linha?.ConexaoTestadaEm);
    }

    public async Task<LinhaCredencialProtegida?> BuscarAsync(
        Guid idCliente, AmbienteProvedor ambiente,
        CancellationToken ct = default)
    {
        const string sql = """
            SELECT access_token_protegido
                       AS "AccessTokenProtegido",
                   segredo_webhook_protegido
                       AS "SegredoWebhookProtegido",
                   conexao_testada_em
                       AS "ConexaoTestadaEm",
                   criado_em AS "CriadoEm",
                   atualizado_em AS "AtualizadoEm"
            FROM credencial_provedor
            WHERE id_cliente = @IdCliente
              AND provedor = @Provedor
              AND ambiente = @Ambiente
            """;
        using var conn = _factory.CreateConnection();
        var linha = await conn
            .QueryFirstOrDefaultAsync<LinhaProtegida>(
                new CommandDefinition(sql,
                    new
                    {
                        IdCliente = idCliente,
                        Provedor = Provedor,
                        Ambiente = AmbienteProvedorTexto
                            .ParaTexto(ambiente),
                    },
                    cancellationToken: ct));
        return linha is null
            ? null
            : new LinhaCredencialProtegida(
                ambiente,
                linha.AccessTokenProtegido,
                linha.SegredoWebhookProtegido,
                linha.ConexaoTestadaEm,
                linha.CriadoEm,
                linha.AtualizadoEm);
    }

    public async Task<bool> SalvarAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, AmbienteProvedor ambiente,
        string accessTokenProtegido,
        string segredoWebhookProtegido,
        bool conexaoTestada, Guid? atorUsuarioId,
        CancellationToken ct = default)
    {
        // xmax <> 0 distingue linha substituída de linha
        // nova no upsert — é o que a trilha registra
        // (cadastrada x substituída), sem uma consulta
        // a mais correndo com outro salvamento.
        const string sql = """
            INSERT INTO credencial_provedor
                (id_cliente, provedor, ambiente,
                 access_token_protegido,
                 segredo_webhook_protegido,
                 conexao_testada_em,
                 criado_por, atualizado_por)
            VALUES
                (@IdCliente, @Provedor, @Ambiente,
                 @AccessTokenProtegido,
                 @SegredoWebhookProtegido,
                 CASE WHEN @ConexaoTestada
                      THEN now() ELSE NULL END,
                 @AtorUsuarioId, @AtorUsuarioId)
            ON CONFLICT (id_cliente, provedor, ambiente)
            DO UPDATE SET
                access_token_protegido =
                    EXCLUDED.access_token_protegido,
                segredo_webhook_protegido =
                    EXCLUDED.segredo_webhook_protegido,
                conexao_testada_em =
                    EXCLUDED.conexao_testada_em,
                atualizado_por = EXCLUDED.atualizado_por,
                atualizado_em = now()
            RETURNING (xmax <> 0) AS "Substituiu"
            """;
        return await connection.QuerySingleAsync<bool>(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    Provedor = Provedor,
                    Ambiente = AmbienteProvedorTexto
                        .ParaTexto(ambiente),
                    AccessTokenProtegido =
                        accessTokenProtegido,
                    SegredoWebhookProtegido =
                        segredoWebhookProtegido,
                    ConexaoTestada = conexaoTestada,
                    AtorUsuarioId = atorUsuarioId,
                },
                transaction: transaction,
                cancellationToken: ct));
    }

    public async Task<bool> RemoverAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, AmbienteProvedor ambiente,
        CancellationToken ct = default)
    {
        const string sql = """
            DELETE FROM credencial_provedor
            WHERE id_cliente = @IdCliente
              AND provedor = @Provedor
              AND ambiente = @Ambiente
            """;
        var afetadas = await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    Provedor = Provedor,
                    Ambiente = AmbienteProvedorTexto
                        .ParaTexto(ambiente),
                },
                transaction: transaction,
                cancellationToken: ct));
        return afetadas > 0;
    }

    public async Task MarcarConexaoTestadaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, AmbienteProvedor ambiente,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE credencial_provedor
            SET conexao_testada_em = now(),
                atualizado_em = now()
            WHERE id_cliente = @IdCliente
              AND provedor = @Provedor
              AND ambiente = @Ambiente
            """;
        await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    Provedor = Provedor,
                    Ambiente = AmbienteProvedorTexto
                        .ParaTexto(ambiente),
                },
                transaction: transaction,
                cancellationToken: ct));
    }

    public async Task TrocarAmbienteAtivoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, AmbienteProvedor ambiente,
        CancellationToken ct = default)
    {
        const string sql = """
            UPDATE cliente
            SET ambiente_provedor_pix_ativo = @Ambiente
            WHERE id = @IdCliente
            """;
        await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    Ambiente = AmbienteProvedorTexto
                        .ParaTexto(ambiente),
                },
                transaction: transaction,
                cancellationToken: ct));
    }

    public async Task InserirEventoTrilhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default)
    {
        const string sql = """
            INSERT INTO evento_trilha
                (id_cliente, tipo_evento, descricao, ator,
                 ator_usuario_id, dados_depois)
            VALUES
                (@IdCliente, @TipoEvento, @Descricao,
                 'vendedor', @AtorUsuarioId,
                 @DadosDepois::jsonb)
            """;
        await connection.ExecuteAsync(
            new CommandDefinition(sql,
                new
                {
                    IdCliente = idCliente,
                    TipoEvento = tipoEvento,
                    Descricao = descricao,
                    AtorUsuarioId = atorUsuarioId,
                    DadosDepois = dadosDepoisJson,
                },
                transaction: transaction,
                cancellationToken: ct));
    }

    // Linhas cruas do Dapper: públicas porque o
    // mapeamento por construtor exige (padrão do
    // ContratoRepository).
    public sealed record LinhaCliente(
        string? AmbienteAtivo, DateTime? UltimoWebhookEm);

    public sealed record LinhaEstado(
        string Ambiente, DateTime CriadoEm,
        DateTime AtualizadoEm, DateTime? ConexaoTestadaEm);

    public sealed record LinhaProtegida(
        string AccessTokenProtegido,
        string SegredoWebhookProtegido,
        DateTime? ConexaoTestadaEm,
        DateTime CriadoEm,
        DateTime AtualizadoEm);
}
