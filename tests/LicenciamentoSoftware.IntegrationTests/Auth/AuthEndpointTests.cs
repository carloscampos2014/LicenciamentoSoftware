using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Infrastructure.Security;
using Npgsql;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LicenciamentoSoftware.IntegrationTests.Auth;

[Trait("Category", "Integration")]
[Collection("AuthTests")]
public sealed class AuthEndpointTests : IDisposable
{
    private readonly ApiWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly TestDatabase _db;

    public AuthEndpointTests(TestDatabase db)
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

    private async Task<Guid> CriarClienteNoBancoAsync()
    {
        var idCliente = Guid.NewGuid();
        using var conn = new NpgsqlConnection(_db.ConnectionString);
        conn.Open();
        await conn.ExecuteAsync("""
            INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, ativo)
            VALUES (@Id, 'Empresa Teste', 2, '11222333000181', 'empresa@teste.com', true)
            """, new { Id = idCliente });
        return idCliente;
    }

    /// <summary>
    /// Cria um usuário direto no banco (o endpoint público POST /auth/register
    /// foi removido — achado 8 — e não pode mais ser usado para seed de testes).
    /// </summary>
    private async Task<Guid> CriarUsuarioNoBancoAsync(
        Guid idCliente, string email, string senha, string papel)
    {
        var idUsuario = Guid.NewGuid();
        var senhaHash = new PasswordHasher().Hash(senha);
        using var conn = new NpgsqlConnection(_db.ConnectionString);
        conn.Open();
        await conn.ExecuteAsync("""
            INSERT INTO usuario (id, id_cliente, nome, email, senha_hash, ativo)
            VALUES (@Id, @IdCliente, 'Usuário Teste', @Email, @SenhaHash, true)
            """, new { Id = idUsuario, IdCliente = idCliente, Email = email, SenhaHash = senhaHash });
        await conn.ExecuteAsync("""
            INSERT INTO usuario_papel (id_usuario, papel)
            VALUES (@IdUsuario, @Papel)
            """, new { IdUsuario = idUsuario, Papel = papel });
        return idUsuario;
    }

    private async Task<string> FazerLoginAsync(string email, string senha)
    {
        var loginResp = await _client.PostAsJsonAsync("/auth/login", new { email, senha });
        loginResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("accessToken").GetString()!;
    }

    [Fact]
    public async Task Register_Removido_RetornaNotFound()
    {
        // POST /auth/register foi removido (achado 8): registro público de
        // usuário em tenant existente permitia criar conta sem convite.
        var idCliente = await CriarClienteNoBancoAsync();

        var response = await _client.PostAsJsonAsync("/auth/register", new
        {
            idCliente,
            nome = "Admin Teste",
            email = "admin@teste.com",
            senha = "Senha@123456"
        });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Login_CredenciaisInvalidas_RetornaUnauthorized()
    {
        var response = await _client.PostAsJsonAsync("/auth/login", new
        {
            email = "inexistente@teste.com",
            senha = "senhaqualquer"
        });

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Login_SemTotp_RetornaTokens()
    {
        var idCliente = await CriarClienteNoBancoAsync();
        await CriarUsuarioNoBancoAsync(idCliente, "login@teste.com", "Senha@123456", "AdministradorCliente");

        // Faz login
        var response = await _client.PostAsJsonAsync("/auth/login", new
        {
            email = "login@teste.com",
            senha = "Senha@123456"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("accessToken").GetString().Should().NotBeNullOrWhiteSpace();
        body.GetProperty("refreshToken").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task EndpointProtegido_SemToken_Retorna401()
    {
        // /clientes requer autenticação
        var response = await _client.GetAsync("/clientes");
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Logout_SemToken_Retorna204()
    {
        // /auth/logout é AllowAnonymous — aceita revogação sem Bearer token
        var response = await _client.PostAsJsonAsync("/auth/logout", new
        {
            refreshToken = "token-invalido-qualquer"
        });

        // Retorna 204 mesmo com token inválido — o handler trata graciosamente
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Refresh_TokenValido_RetornaNovosPar()
    {
        var idCliente = await CriarClienteNoBancoAsync();
        await CriarUsuarioNoBancoAsync(idCliente, "refresh@teste.com", "Senha@123456", "AdministradorCliente");

        var loginResp = await _client.PostAsJsonAsync("/auth/login", new
        {
            email = "refresh@teste.com",
            senha = "Senha@123456"
        });

        var loginBody = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        var refreshToken = loginBody.GetProperty("refreshToken").GetString()!;

        var refreshResp = await _client.PostAsJsonAsync("/auth/refresh", new
        {
            refreshToken
        });

        refreshResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var refreshBody = await refreshResp.Content.ReadFromJsonAsync<JsonElement>();
        refreshBody.GetProperty("accessToken").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Refresh_TokenRevogado_Retorna401()
    {
        var idCliente = await CriarClienteNoBancoAsync();
        await CriarUsuarioNoBancoAsync(idCliente, "revogado@teste.com", "Senha@123456", "AdministradorCliente");

        var loginResp = await _client.PostAsJsonAsync("/auth/login", new
        {
            email = "revogado@teste.com",
            senha = "Senha@123456"
        });

        var loginBody = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        var refreshToken = loginBody.GetProperty("refreshToken").GetString()!;
        var accessToken = loginBody.GetProperty("accessToken").GetString()!;

        // Faz logout (revoga o refresh token)
        _client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        await _client.PostAsJsonAsync("/auth/logout", new { refreshToken });
        _client.DefaultRequestHeaders.Authorization = null;

        // Tenta usar o refresh token revogado
        var refreshResp = await _client.PostAsJsonAsync("/auth/refresh", new { refreshToken });
        refreshResp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Leitor_CriarUsuario_Retorna403()
    {
        // Achado 4: a policy AdministradorCliente agora exige o papel no JWT.
        // Um Leitor autenticado não pode criar usuários.
        var idCliente = await CriarClienteNoBancoAsync();
        await CriarUsuarioNoBancoAsync(idCliente, "leitor@teste.com", "Senha@123456", "Leitor");

        var accessToken = await FazerLoginAsync("leitor@teste.com", "Senha@123456");
        _client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _client.PostAsJsonAsync("/usuarios", new
        {
            nome = "Novo Usuário",
            email = "novo@teste.com",
            senha = "Senha@123456",
            papel = "OperadorCliente"
        });

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task AdministradorCliente_CriarUsuario_Retorna201()
    {
        var idCliente = await CriarClienteNoBancoAsync();
        await CriarUsuarioNoBancoAsync(idCliente, "admin@teste.com", "Senha@123456", "AdministradorCliente");

        var accessToken = await FazerLoginAsync("admin@teste.com", "Senha@123456");
        _client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _client.PostAsJsonAsync("/usuarios", new
        {
            nome = "Novo Usuário",
            email = "novo@teste.com",
            senha = "Senha@123456",
            papel = "OperadorCliente"
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Leitor_ListarUsuarios_Retorna200()
    {
        // A policy Leitor aceita qualquer papel conhecido — leitura continua
        // permitida para Leitor.
        var idCliente = await CriarClienteNoBancoAsync();
        await CriarUsuarioNoBancoAsync(idCliente, "leitor2@teste.com", "Senha@123456", "Leitor");

        var accessToken = await FazerLoginAsync("leitor2@teste.com", "Senha@123456");
        _client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);

        var response = await _client.GetAsync("/usuarios");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
