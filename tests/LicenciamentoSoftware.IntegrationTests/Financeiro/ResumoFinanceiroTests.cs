using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Application.Financeiro.Queries;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Tela do vendedor de ponta a ponta com PostgreSQL real
/// (tarefa 1.6):
///   T1.6.1 lista de títulos por cliente final com vencimento,
///          situação exibida e saldo; filtros por situação,
///          cliente final e faixa de vencimento conferem com os
///          títulos gravados; lista de contratos mostra o
///          próximo vencimento em aberto;
///   T1.6.2 resumo (vencidos, próximos 30 dias, mês seguinte)
///          bate com a soma dos SALDOS dos títulos abertos —
///          baixa parcial abate, baixado/cancelado não entra;
///          isolamento entre vendedores; conta com a flag
///          desligada vê o resumo normalmente.
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection (mesmo padrão dos demais
///   testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class ResumoFinanceiroTests : IDisposable
{
    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public ResumoFinanceiroTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_resumo_{Guid.NewGuid():N}";
        _connectionString = ReplaceDatabase(baseConn, _testDatabase);
        new DatabaseMigrator(_connectionString).MigrateUp();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        GC.SuppressFinalize(this);

        try
        {
            var adminConn = ReplaceDatabase(_connectionString, "postgres");
            using var conn = new NpgsqlConnection(adminConn);
            conn.Open();
            conn.Execute($"DROP DATABASE IF EXISTS \"{_testDatabase}\" WITH (FORCE)");
        }
        catch
        {
            // Ignora falha no cleanup
        }
    }

    // Título semeado: vencimento, saldo esperado e se está aberto.
    // As somas esperadas do resumo são calculadas desta lista com
    // as definições das faixas — a agregação SQL tem que bater.
    private sealed record TituloSemeado(
        DateTime Vencimento, long SaldoCentavos, bool Aberto);

    [Fact]
    public async Task T162_Resumo_SomaSaldosAbertosPorFaixaComIsolamento()
    {
        using var conn = Abrir();
        var hoje = DateTime.UtcNow.Date;
        var meioMesSeguinte = new DateTime(hoje.Year, hoje.Month, 1)
            .AddMonths(1).AddDays(14);

        var vendedorA = SemearVendedor(conn, moduloAtivo: true);
        var contratoA = SemearContrato(conn, vendedorA, "Cliente Final A");
        var semeados = new List<TituloSemeado>();
        var numero = 0;

        void Semear(DateTime vencimento, long valor, long baixa = 0,
            string status = "aberto")
        {
            numero++;
            var titulo = SemearTitulo(
                conn, contratoA, numero, vencimento, valor, status);
            if (baixa > 0)
                SemearBaixa(conn, titulo, baixa, hoje.AddDays(-1));
            semeados.Add(new TituloSemeado(
                vencimento, valor - baixa,
                Aberto: status == "aberto" && baixa < valor));
        }

        Semear(hoje.AddDays(-10), 10_000);               // vencido
        Semear(hoje.AddDays(-5), 20_000, baixa: 5_000);  // vencido parcial
        Semear(hoje, 30_000);                            // borda: hoje
        Semear(hoje.AddDays(30), 40_000);                // borda: hoje+30
        Semear(hoje.AddDays(31), 50_000);                // fora dos 30 dias
        Semear(meioMesSeguinte, 80_000);                 // mês seguinte
        Semear(hoje.AddDays(-3), 60_000, baixa: 60_000); // baixado: fora
        Semear(hoje.AddDays(10), 70_000, status: "cancelado"); // fora

        // Outro vendedor com título vencido: não entra no resumo A.
        var vendedorB = SemearVendedor(conn, moduloAtivo: true);
        var contratoB = SemearContrato(conn, vendedorB, "Cliente Final B");
        SemearTitulo(conn, contratoB, 1, hoje.AddDays(-2), 99_900, "aberto");

        var handler = new ObterResumoFinanceiroHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedorA);
        var resumo = resultado.Should()
            .BeOfType<ObterResumoResult.Sucesso>().Subject.Resumo;

        var inicioMesSeguinte = new DateTime(hoje.Year, hoje.Month, 1)
            .AddMonths(1);
        var fimMesSeguinte = inicioMesSeguinte.AddMonths(1).AddDays(-1);

        resumo.DataReferencia.Should().Be(hoje);
        resumo.Vencidos.TotalCentavos.Should().Be(Soma(semeados,
            t => t.Vencimento < hoje));
        resumo.Vencidos.QuantidadeTitulos.Should().Be(Conta(semeados,
            t => t.Vencimento < hoje));
        resumo.Proximos30Dias.TotalCentavos.Should().Be(Soma(semeados,
            t => t.Vencimento >= hoje && t.Vencimento <= hoje.AddDays(30)));
        resumo.Proximos30Dias.QuantidadeTitulos.Should().Be(Conta(semeados,
            t => t.Vencimento >= hoje && t.Vencimento <= hoje.AddDays(30)));
        resumo.Proximos30Dias.Inicio.Should().Be(hoje);
        resumo.Proximos30Dias.Fim.Should().Be(hoje.AddDays(30));
        resumo.MesSeguinte.TotalCentavos.Should().Be(Soma(semeados,
            t => t.Vencimento >= inicioMesSeguinte
                 && t.Vencimento <= fimMesSeguinte));
        resumo.MesSeguinte.QuantidadeTitulos.Should().Be(Conta(semeados,
            t => t.Vencimento >= inicioMesSeguinte
                 && t.Vencimento <= fimMesSeguinte));
        resumo.MesSeguinte.Inicio.Should().Be(inicioMesSeguinte);
        resumo.MesSeguinte.Fim.Should().Be(fimMesSeguinte);

        // Isolamento: o resumo de B só tem o título dele.
        var resultadoB = await handler.HandleAsync(vendedorB);
        var resumoB = resultadoB.Should()
            .BeOfType<ObterResumoResult.Sucesso>().Subject.Resumo;
        resumoB.Vencidos.TotalCentavos.Should().Be(99_900);
        resumoB.Vencidos.QuantidadeTitulos.Should().Be(1);
        resumoB.Proximos30Dias.TotalCentavos.Should().Be(0);
        resumoB.MesSeguinte.TotalCentavos.Should().Be(0);
    }

    [Fact]
    public async Task T162_FlagDesligada_ResumoNormal()
    {
        using var conn = Abrir();
        var hoje = DateTime.UtcNow.Date;
        var vendedor = SemearVendedor(conn, moduloAtivo: false);
        var contrato = SemearContrato(conn, vendedor, "Cliente Final C");
        SemearTitulo(conn, contrato, 1, hoje.AddDays(-2), 10_000, "aberto");

        var handler = new ObterResumoFinanceiroHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor);

        var resumo = resultado.Should()
            .BeOfType<ObterResumoResult.Sucesso>().Subject.Resumo;
        resumo.Vencidos.TotalCentavos.Should().Be(10_000);
        resumo.Vencidos.QuantidadeTitulos.Should().Be(1);
    }

    [Fact]
    public async Task T161_ListaTitulos_FiltrosConferemComGravados()
    {
        using var conn = Abrir();
        var hoje = DateTime.UtcNow.Date;
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contratoA = SemearContrato(conn, vendedor, "Cliente Final A");
        var contratoB = SemearContrato(conn, vendedor, "Cliente Final B");

        var vencido = SemearTitulo(
            conn, contratoA, 1, hoje.AddDays(-10), 10_000, "aberto");
        var vencidoParcial = SemearTitulo(
            conn, contratoA, 2, hoje.AddDays(-5), 20_000, "aberto");
        SemearBaixa(conn, vencidoParcial, 5_000, hoje.AddDays(-1));
        var aVencer = SemearTitulo(
            conn, contratoB, 1, hoje.AddDays(10), 30_000, "aberto");
        SemearTitulo(conn, contratoB, 2, hoje.AddDays(40), 40_000, "aberto");

        var repo = new ContratoRepository(
            new DbConnectionFactory(_connectionString));
        var handler = new ListarTitulosHandler(repo);

        // Situação exibida: vencidos com saldo (parcial abateu).
        var paginaVencidos = await ListarAsync(handler, new ListarTitulosQuery
        {
            IdCliente = vendedor, Situacao = "vencido",
            Pagina = 1, TamanhoPagina = 20,
        });
        paginaVencidos.Itens.Select(t => t.Id)
            .Should().BeEquivalentTo([vencido, vencidoParcial]);
        paginaVencidos.Itens.Single(t => t.Id == vencidoParcial)
            .SaldoCentavos.Should().Be(15_000);
        paginaVencidos.Itens.Should().OnlyContain(
            t => t.SituacaoExibida == "vencido" && t.ClienteNome == "Cliente Final A");

        // Cliente final: só os títulos daquele cliente.
        var paginaClienteB = await ListarAsync(handler, new ListarTitulosQuery
        {
            IdCliente = vendedor, ClienteFinal = "Final B",
            Pagina = 1, TamanhoPagina = 20,
        });
        paginaClienteB.Total.Should().Be(2);
        paginaClienteB.Itens.Should().OnlyContain(
            t => t.ClienteNome == "Cliente Final B");

        // Faixa de vencimento inclusiva nos dois lados.
        var paginaFaixa = await ListarAsync(handler, new ListarTitulosQuery
        {
            IdCliente = vendedor,
            VencimentoDe = hoje.AddDays(-5),
            VencimentoAte = hoje.AddDays(10),
            Pagina = 1, TamanhoPagina = 20,
        });
        paginaFaixa.Itens.Select(t => t.Id)
            .Should().BeEquivalentTo([vencidoParcial, aVencer]);

        // Faixa invertida é inválida, não lista vazia silenciosa.
        var invertida = await handler.HandleAsync(new ListarTitulosQuery
        {
            IdCliente = vendedor,
            VencimentoDe = hoje.AddDays(10),
            VencimentoAte = hoje,
            Pagina = 1, TamanhoPagina = 20,
        });
        invertida.Should().BeOfType<ListarTitulosResult.Invalido>();

        // Lista de contratos: próximo vencimento em aberto.
        var contratos = await repo.ListarAsync(
            vendedor, null, null, null, 1, 20);
        contratos.Itens.Single(c => c.Id == contratoA)
            .ProximoVencimento.Should().Be(hoje.AddDays(-10));
        contratos.Itens.Single(c => c.Id == contratoB)
            .ProximoVencimento.Should().Be(hoje.AddDays(10));
    }

    private static long Soma(
        List<TituloSemeado> semeados, Func<TituloSemeado, bool> faixa) =>
        semeados.Where(t => t.Aberto && faixa(t)).Sum(t => t.SaldoCentavos);

    private static int Conta(
        List<TituloSemeado> semeados, Func<TituloSemeado, bool> faixa) =>
        semeados.Count(t => t.Aberto && faixa(t));

    private static async Task<PagedResult<TituloResult>> ListarAsync(
        ListarTitulosHandler handler, ListarTitulosQuery query)
    {
        var resultado = await handler.HandleAsync(query);
        return resultado.Should()
            .BeOfType<ListarTitulosResult.Sucesso>().Subject.Pagina;
    }

    private static Guid SemearVendedor(NpgsqlConnection conn, bool moduloAtivo)
    {
        var cliente = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
            });
        return cliente;
    }

    private static Guid SemearContrato(
        NpgsqlConnection conn, Guid vendedor, string clienteNome)
    {
        var contrato = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO contrato
                  (id, id_cliente, cliente_nome, tipo, periodicidade,
                   valor_periodo_centavos, quantidade_contratada, status)
              VALUES (@Id, @Cliente, @Nome, 'assinatura', 'mensal',
                      10000, 1, 'ativo')",
            new { Id = contrato, Cliente = vendedor, Nome = clienteNome });
        return contrato;
    }

    private static Guid SemearTitulo(
        NpgsqlConnection conn, Guid contrato, int numero,
        DateTime vencimento, long valorCentavos, string status)
    {
        var titulo = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO titulo
                  (id, contrato_id, numero, tipo, valor_centavos,
                   vencimento, status)
              VALUES (@Id, @Contrato, @Numero, 'periodo', @Valor,
                      @Vencimento, @Status)",
            new
            {
                Id = titulo, Contrato = contrato, Numero = numero,
                Valor = valorCentavos, Vencimento = vencimento,
                Status = status,
            });
        return titulo;
    }

    private static void SemearBaixa(
        NpgsqlConnection conn, Guid titulo, long valorCentavos,
        DateTime dataBaixa)
    {
        conn.Execute(
            @"INSERT INTO baixa
                  (titulo_id, tipo, valor_centavos, data_baixa, origem,
                   forma_recebimento)
              VALUES (@Titulo, 'baixa', @Valor, @Data, 'manual',
                      'pix_manual')",
            new { Titulo = titulo, Valor = valorCentavos, Data = dataBaixa });
    }

    private NpgsqlConnection Abrir()
    {
        var conn = new NpgsqlConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static string ReplaceDatabase(string connectionString, string newDatabase)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = newDatabase,
        };
        return builder.ConnectionString;
    }
}
