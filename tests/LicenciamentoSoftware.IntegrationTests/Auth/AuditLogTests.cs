using Dapper;
using FluentAssertions;
using Npgsql;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LicenciamentoSoftware.IntegrationTests.Auth;

/// <summary>
/// Garante que operações de escrita geram entrada no log_operacao.
/// </summary>
[Trait("Category", "Integration")]
[Collection("AuthTests")]
public sealed class AuditLogTests : IDisposable
{
    private readonly ApiWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly TestDatabase _db;

    public AuditLogTests(TestDatabase db)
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

    [Fact]
    public async Task Cadastrar_GeraLogDeInsercaoNoUsuario()
    {
        // POST /auth/register foi removido (achado 8); o fluxo que ainda cria
        // usuário com log de auditoria é o auto-cadastro público /auth/cadastrar.
        var response = await _client.PostAsJsonAsync("/auth/cadastrar", new
        {
            razaoSocial = "Empresa Audit",
            tipoInscricao = 2,
            numeroInscricao = "11222333000181",
            emailCliente = "audit@empresa.com",
            telefone = (string?)null,
            nomeResponsavel = "Audit Teste",
            emailResponsavel = "auditlog@teste.com",
            senha = "Senha@123456",
            aceiteLgpd = true
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var idUsuario = body.GetProperty("idUsuario").GetString()!;

        // Verifica se o log foi gerado para este usuário
        using var conn = new NpgsqlConnection(_db.ConnectionString);
        conn.Open();

        var logs = (await conn.QueryAsync<dynamic>("""
            SELECT entidade, operacao, id_registro
            FROM log_operacao
            WHERE entidade = 'Usuario'
              AND id_registro = @IdRegistro
            """, new { IdRegistro = Guid.Parse(idUsuario) })).ToList();

        logs.Should().HaveCount(1);
        ((string)logs[0].operacao).Should().Be("I");
    }
}
