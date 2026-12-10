using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Infrastructure.Security;
using Npgsql;
using System.Net.Http.Json;
using System.Text.Json;

namespace LicenciamentoSoftware.IntegrationTests.Auth;

/// <summary>
/// Garante que o IdCliente vem sempre do JWT e não do body.
/// Um usuário do tenant A não pode acessar recursos do tenant B.
/// </summary>
[Trait("Category", "Integration")]
[Collection("AuthTests")]
public sealed class TenantIsolationTests : IDisposable
{
    private readonly ApiWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly TestDatabase _db;

    public TenantIsolationTests(TestDatabase db)
    {
        _db = db;
        _db.LimparDados();
        _factory = new ApiWebApplicationFactory(db.ConnectionString);
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task<Guid> CriarClienteAsync(string email)
    {
        var id = Guid.NewGuid();
        using var conn = new NpgsqlConnection(_db.ConnectionString);
        conn.Open();
        await conn.ExecuteAsync("""
            INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, ativo)
            VALUES (@Id, @RazaoSocial, 2, @Inscricao, @Email, true)
            """, new
        {
            Id = id,
            RazaoSocial = $"Empresa {id}",
            Inscricao = Guid.NewGuid().ToString("N")[..14],
            Email = email,
        });
        return id;
    }

    /// <summary>
    /// Cria um usuário direto no banco (o endpoint público POST /auth/register
    /// foi removido — achado 8 — e não pode mais ser usado para seed de testes).
    /// </summary>
    private async Task CriarUsuarioAsync(Guid idCliente, string email, string senha, string papel)
    {
        var idUsuario = Guid.NewGuid();
        var senhaHash = new PasswordHasher().Hash(senha);
        using var conn = new NpgsqlConnection(_db.ConnectionString);
        conn.Open();
        await conn.ExecuteAsync("""
            INSERT INTO usuario (id, id_cliente, nome, email, senha_hash, ativo)
            VALUES (@Id, @IdCliente, 'Usuário', @Email, @SenhaHash, true)
            """, new { Id = idUsuario, IdCliente = idCliente, Email = email, SenhaHash = senhaHash });
        await conn.ExecuteAsync("""
            INSERT INTO usuario_papel (id_usuario, papel)
            VALUES (@IdUsuario, @Papel)
            """, new { IdUsuario = idUsuario, Papel = papel });
    }

    private async Task<string> CriarUsuarioEFazerLoginAsync(Guid idCliente, string email, string senha)
    {
        await CriarUsuarioAsync(idCliente, email, senha, "AdministradorCliente");

        var loginResp = await _client.PostAsJsonAsync("/auth/login", new { email, senha });
        var body = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("accessToken").GetString()!;
    }

    [Fact]
    public async Task MesmoEmailEmTenantsDiferentes_ConflitaNoBanco()
    {
        // E-mail é globalmente único no schema (uq_usuario_email) — não por
        // tenant. O segundo INSERT com o mesmo e-mail deve violar a constraint.
        var idClienteA = await CriarClienteAsync("empresaa@teste.com");
        var idClienteB = await CriarClienteAsync("empresab@teste.com");

        await CriarUsuarioAsync(idClienteA, "shared@teste.com", "Senha@123456", "AdministradorCliente");

        var act = () => CriarUsuarioAsync(idClienteB, "shared@teste.com", "Senha@123456", "AdministradorCliente");

        var ex = await act.Should().ThrowAsync<PostgresException>();
        ex.Which.SqlState.Should().Be("23505"); // unique_violation
    }

    [Fact]
    public async Task JWT_IdClienteVemDoToken_NaoDoBody()
    {
        var idClienteA = await CriarClienteAsync("tenanta@teste.com");
        var tokenA = await CriarUsuarioEFazerLoginAsync(
            idClienteA, "adminA@teste.com", "Senha@123456");

        // O token de A contém IdCliente=A nas claims
        // Não existe endpoint que aceite IdCliente do body ainda (Fase 5)
        // Mas podemos verificar que o token decodificado tem o claim correto
        var partes = tokenA.Split('.');
        partes.Should().HaveCount(3); // header.payload.signature

        var payload = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(PadBase64(partes[1])));
        var json = JsonDocument.Parse(payload);

        json.RootElement.GetProperty("id_cliente").GetString()
            .Should().Be(idClienteA.ToString());
    }

    private static string PadBase64(string base64)
    {
        switch (base64.Length % 4)
        {
            case 2: return base64 + "==";
            case 3: return base64 + "=";
            default: return base64;
        }
    }
}
