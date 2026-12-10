extern alias AdminAssembly;
using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Infrastructure.Persistence;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Auth;

/// <summary>
/// Achado 26 (pentest 2026-12-10): o SQL dinâmico de
/// AdminMetricasRepository.ListarValidacoesAsync interpola apenas
/// fragmentos fixos no WHERE e passa os valores via DynamicParameters tipados,
/// mas a construção é frágil — uma alteração futura pode interpolar o valor.
/// Estes testes garantem que payloads de injeção nos filtros se comportam
/// como valores literais (sem retorno indevido, sem erro, sem dano à tabela).
/// </summary>
[Trait("Category", "Integration")]
[Collection("AuthTests")]
public sealed class AdminMetricasRepositoryTests
{
    private readonly TestDatabase _db;
    private readonly AdminAssembly::LicenciamentoSoftware.Admin.AdminMetricasRepository _repo;

    public AdminMetricasRepositoryTests(TestDatabase db)
    {
        _db = db;
        _db.LimparDados();
        _repo = new AdminAssembly::LicenciamentoSoftware.Admin.AdminMetricasRepository(new DbConnectionFactory(db.ConnectionString));
    }

    /// <summary>
    /// Semeia 1 linha em validacao_log (resultado 'sucesso') com a cadeia
    /// cliente → cliente_final → aplicacao → licenca exigida pelas FKs.
    /// </summary>
    private async Task SemearValidacaoAsync()
    {
        var idCliente      = Guid.NewGuid();
        var idClienteFinal = Guid.NewGuid();
        var idAplicacao    = Guid.NewGuid();
        var idLicenca      = Guid.NewGuid();
        var inscricao      = Guid.NewGuid().ToString("N")[..14];

        using var conn = new NpgsqlConnection(_db.ConnectionString);
        conn.Open();

        // Limpa resíduos de outros testes (LimparDados não trunca validacao_log).
        await conn.ExecuteAsync("DELETE FROM validacao_log");

        await conn.ExecuteAsync("""
            INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, ativo)
            VALUES (@Id, 'Empresa Teste', 2, @Inscricao, 'teste@exemplo.com', true)
            """, new { Id = idCliente, Inscricao = inscricao });

        await conn.ExecuteAsync("""
            INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email, ativo)
            VALUES (@Id, @IdCliente, 'Final Teste', 2, @Inscricao, 'final@exemplo.com', true)
            """, new { Id = idClienteFinal, IdCliente = idCliente, Inscricao = inscricao });

        await conn.ExecuteAsync("""
            INSERT INTO aplicacao (id, id_cliente, titulo, id_tipo_licenca, ativo)
            VALUES (@Id, @IdCliente, 'App Teste', '11111111-1111-1111-1111-111111111111', true)
            """, new { Id = idAplicacao, IdCliente = idCliente });

        await conn.ExecuteAsync("""
            INSERT INTO licenca (id, id_cliente, id_cliente_final, id_aplicativo, ativo)
            VALUES (@Id, @IdCliente, @IdClienteFinal, @IdAplicacao, true)
            """, new
        {
            Id = idLicenca,
            IdCliente = idCliente,
            IdClienteFinal = idClienteFinal,
            IdAplicacao = idAplicacao,
        });

        await conn.ExecuteAsync("""
            INSERT INTO validacao_log (id_licenca, tipo_operacao, resultado, motivo_erro, ip_origem)
            VALUES (@IdLicenca, 'login', 'sucesso', NULL, '127.0.0.1')
            """, new { IdLicenca = idLicenca });
    }

    [Theory]
    // Payload clássico: se interpolado, "' OR '1'='1" faria o filtro retornar tudo.
    [InlineData("' OR '1'='1", null, null)]
    [InlineData(null, "' OR '1'='1", null)]
    [InlineData(null, null, "' OR '1'='1")]
    // Variante com comentário e tentativa de encerrar a query.
    [InlineData("' OR 1=1 --", null, null)]
    [InlineData(null, "login' OR '1'='1", null)]
    public async Task ListarValidacoesAsync_FiltroComInjecao_NaoRetornaRegistros(
        string? resultado, string? tipoOperacao, string? motivo)
    {
        await SemearValidacaoAsync();

        var (itens, total) = await _repo.ListarValidacoesAsync(
            1, 50, resultado, tipoOperacao, motivo, null, null);

        total.Should().Be(0, "o payload deve ser tratado como valor literal, sem casar nenhuma linha");
        itens.Should().BeEmpty();

        // A tabela continua intacta (nenhum DROP/DELETE injetado surtiu efeito).
        using var conn = new NpgsqlConnection(_db.ConnectionString);
        var restantes = await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM validacao_log");
        restantes.Should().Be(1);
    }

    [Fact]
    public async Task ListarValidacoesAsync_FiltroLegitimo_RetornaRegistro()
    {
        // Controle: prova que o filtro funciona e que o teste acima não é vácuo
        // (um filtro que sempre retornasse 0 passaria no teste de injeção sem testar nada).
        await SemearValidacaoAsync();

        var (_, totalSucesso) = await _repo.ListarValidacoesAsync(1, 50, "sucesso", null, null, null, null);
        totalSucesso.Should().Be(1);

        var (_, totalSemFiltro) = await _repo.ListarValidacoesAsync(1, 50, null, null, null, null, null);
        totalSemFiltro.Should().Be(1);

        var (_, totalOutro) = await _repo.ListarValidacoesAsync(1, 50, "erro", null, null, null, null);
        totalOutro.Should().Be(0);
    }
}
