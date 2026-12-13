using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Encargos do atraso de ponta a ponta com PostgreSQL real
/// (tarefa 2.2, decisão E3):
///   T2.2.1 composição aberta recalculada no dia: R$ 270,00 com
///          20 dias de atraso → multa R$ 5,40, juros R$ 1,80,
///          total R$ 277,20, na lista de títulos do contrato e
///          no resumo do vendedor;
///   T2.2.2 baixa parcial abate juros → multa → principal, a
///          decomposição fica gravada e a composição fecha;
///          quitar o total devido estende a vigência;
///   T2.2.3 encargos zerados no contrato não cobram nada;
///          título a vencer não tem encargo;
///   excesso acima do total devido é rejeitado limpo e o
///   estorno desfaz a decomposição original.
/// Datas relativas a hoje em America/Sao_Paulo (decisão E7), a
/// mesma referência da composição exibida.
/// </summary>
[Trait("Category", "Integration")]
public class EncargosFinanceiroTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public EncargosFinanceiroTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_encargos_{Guid.NewGuid():N}";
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
            conn.Execute(
                $"DROP DATABASE IF EXISTS \"{_testDatabase}\" WITH (FORCE)");
        }
        catch
        {
            // Ignora falha no cleanup
        }
    }

    // T2.2.1 + T2.2.2 — exemplo fechado da E3 de ponta a ponta.
    [Fact]
    public async Task T221_T222_ComposicaoAbertaEParcialNaOrdem()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var licenca = SemearLicenca(conn, vendedor);
        var hoje = HojeSaoPaulo();
        var inicio = hoje.AddDays(-20);

        // 3 × R$ 100,00 com 10% de desconto = R$ 270,00/mês;
        // primeiro título vence no início, 20 dias atrás.
        var contrato = await CriarContratoAsync(
            vendedor.Cliente, licenca, inicio);
        var titulo = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        titulo.ValorCentavos.Should().Be(27_000);
        titulo.SaldoCentavos.Should().Be(27_000);
        titulo.DiasAtraso.Should().Be(20);
        titulo.MultaCentavos.Should().Be(540);
        titulo.JurosCentavos.Should().Be(180);
        titulo.TotalDevidoCentavos.Should().Be(27_720);

        // Resumo fala a mesma conta: principal separado dos
        // encargos abertos da faixa de vencidos.
        var resumo = await ResumoAsync(vendedor.Cliente);
        resumo.Vencidos.TotalCentavos.Should().Be(27_000);
        resumo.Vencidos.MultaCentavos.Should().Be(540);
        resumo.Vencidos.JurosCentavos.Should().Be(180);
        resumo.Vencidos.TotalDevidoCentavos.Should().Be(27_720);

        // Acima do total devido: rejeitado limpo, nada gravado.
        var excesso = await BaixarAsync(
            vendedor.Cliente, titulo.Id, 27_721, hoje);
        excesso.Should().BeOfType<RegistrarBaixaResult.Invalido>();
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM baixa WHERE titulo_id = @Id",
            new { Id = titulo.Id }).Should().Be(0);

        // Parcial de R$ 100,00: juros → multa → principal.
        var parcial = await BaixarAsync(
            vendedor.Cliente, titulo.Id, 10_000, hoje);
        var parcialOk = parcial.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>().Subject.Resultado;
        parcialOk.QuitouTitulo.Should().BeFalse();
        parcialOk.Baixa.ValorJurosCentavos.Should().Be(180);
        parcialOk.Baixa.ValorMultaCentavos.Should().Be(540);
        parcialOk.Baixa.ValorPrincipalCentavos.Should().Be(9_280);
        parcialOk.Titulo.SaldoCentavos.Should().Be(17_720);
        parcialOk.Titulo.MultaCentavos.Should().Be(0);
        parcialOk.Titulo.JurosCentavos.Should().Be(0);
        parcialOk.Titulo.TotalDevidoCentavos.Should().Be(17_720);
        parcialOk.Titulo.Status.Should().Be("aberto");

        // Quitar o restante devido estende um período sobre o
        // fim do teste declarado (início + 7 dias + 1 mês).
        var quitacao = await BaixarAsync(
            vendedor.Cliente, titulo.Id, 17_720, hoje);
        var quitacaoOk = quitacao.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>().Subject.Resultado;
        quitacaoOk.QuitouTitulo.Should().BeTrue();
        quitacaoOk.Titulo.Status.Should().Be("baixado");
        quitacaoOk.Titulo.SaldoCentavos.Should().Be(0);
        quitacaoOk.Titulo.TotalDevidoCentavos.Should().Be(0);
        quitacaoOk.VigenciaFim.Should().Be(inicio.AddDays(7).AddMonths(1));
    }

    // T2.2.3 — percentuais zerados na régua do contrato desligam
    // os encargos; título a vencer nunca tem encargo.
    [Fact]
    public async Task T223_EncargosZeradosEAVencerNaoCobram()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var hoje = HojeSaoPaulo();

        var licenca = SemearLicenca(conn, vendedor);
        var contrato = await CriarContratoAsync(
            vendedor.Cliente, licenca, hoje.AddDays(-20));
        conn.Execute(
            @"UPDATE configuracao_regua
              SET multa_percentual = 0, juros_mensal_percentual = 0
              WHERE contrato_id = @Id",
            new { Id = contrato.Id });

        var vencido = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        vencido.DiasAtraso.Should().Be(20);
        vencido.MultaCentavos.Should().Be(0);
        vencido.JurosCentavos.Should().Be(0);
        vencido.TotalDevidoCentavos.Should().Be(27_000);

        // Quitar pelo principal, sem encargo, funciona como na
        // Fase 1.
        var baixa = await BaixarAsync(
            vendedor.Cliente, vencido.Id, 27_000, hoje);
        baixa.Should().BeOfType<RegistrarBaixaResult.Sucesso>()
            .Which.Resultado.QuitouTitulo.Should().BeTrue();

        // Contrato começando hoje: título a vencer, sem encargo.
        var licenca2 = SemearLicenca(conn, vendedor);
        var contrato2 = await CriarContratoAsync(
            vendedor.Cliente, licenca2, hoje);
        var aVencer = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato2.Id))
            .Should().ContainSingle().Subject;
        aVencer.DiasAtraso.Should().Be(0);
        aVencer.MultaCentavos.Should().Be(0);
        aVencer.JurosCentavos.Should().Be(0);
        aVencer.TotalDevidoCentavos.Should().Be(27_000);
    }

    // Estorno de quitação com encargos: reabre principal, multa
    // e juros como estavam, com a mesma decomposição gravada.
    [Fact]
    public async Task Estorno_DesfazDecomposicaoEComposicaoVolta()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var licenca = SemearLicenca(conn, vendedor);
        var hoje = HojeSaoPaulo();
        var contrato = await CriarContratoAsync(
            vendedor.Cliente, licenca, hoje.AddDays(-20));
        var titulo = (await TitulosDoContratoAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;

        var quitacao = await BaixarAsync(
            vendedor.Cliente, titulo.Id, 27_720, hoje);
        var quitacaoOk = quitacao.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>().Subject.Resultado;
        quitacaoOk.QuitouTitulo.Should().BeTrue();
        quitacaoOk.Baixa.ValorJurosCentavos.Should().Be(180);
        quitacaoOk.Baixa.ValorMultaCentavos.Should().Be(540);
        quitacaoOk.Baixa.ValorPrincipalCentavos.Should().Be(27_000);

        var estorno = await EstornarAsync(
            vendedor.Cliente, quitacaoOk.Baixa.Id, "lançado em duplicidade");
        var estornoOk = estorno.Should()
            .BeOfType<EstornarBaixaResult.Sucesso>().Subject.Resultado;
        estornoOk.Baixa.ValorCentavos.Should().Be(-27_720);
        estornoOk.Baixa.ValorJurosCentavos.Should().Be(180);
        estornoOk.Baixa.ValorMultaCentavos.Should().Be(540);
        estornoOk.Baixa.ValorPrincipalCentavos.Should().Be(27_000);
        estornoOk.Titulo.Status.Should().Be("aberto");
        estornoOk.Titulo.SaldoCentavos.Should().Be(27_000);
        estornoOk.Titulo.MultaCentavos.Should().Be(540);
        estornoOk.Titulo.JurosCentavos.Should().Be(180);
        estornoOk.Titulo.TotalDevidoCentavos.Should().Be(27_720);
    }

    private static DateTime HojeSaoPaulo()
        => TimeZoneInfo.ConvertTime(
            DateTimeOffset.UtcNow,
            TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo")).Date;

    private async Task<ContratoDetalheResult> CriarContratoAsync(
        Guid vendedor, Guid licenca, DateTime inicio)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(new CriarContratoCommand(
            IdCliente: vendedor,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "assinatura",
            Periodicidade: "mensal",
            DataInicio: inicio,
            DiaVencimento: inicio.Day,
            PeriodoTesteDias: 7,
            TipoContagem: "usuario",
            QuantidadeContratada: 3,
            PrecoUnitarioCentavos: 10_000,
            DescontoPercentual: 10m,
            NumeroParcelas: null,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: null));
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>().Subject.Contrato;
    }

    private async Task<RegistrarBaixaResult> BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos, DateTime dataBaixa)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new RegistrarBaixaCommand(
            vendedor, null, tituloId, dataBaixa, valorCentavos,
            "pix_manual", null));
    }

    private async Task<EstornarBaixaResult> EstornarAsync(
        Guid vendedor, Guid baixaId, string motivo)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new EstornarBaixaHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            new EstornarBaixaCommand(vendedor, null, baixaId, motivo));
    }

    private async Task<IReadOnlyList<TituloResult>> TitulosDoContratoAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>().Subject.Titulos;
    }

    private async Task<ResumoFinanceiroResult> ResumoAsync(Guid vendedor)
    {
        var handler = new ObterResumoFinanceiroHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(vendedor);
        return resultado.Should()
            .BeOfType<ObterResumoResult.Sucesso>().Subject.Resumo;
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(NpgsqlConnection conn)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, TRUE)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = cliente, Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO aplicacao (id, id_cliente, titulo, id_tipo_licenca)
              VALUES (@Id, @Cliente, 'Aplicação Teste', @Tipo)",
            new { Id = aplicacao, Cliente = cliente, Tipo = TipoPeriodo });

        return new VendedorSemeado(cliente, clienteFinal, aplicacao);
    }

    private static Guid SemearLicenca(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var clienteFinal = Guid.NewGuid();
        var sufixo = clienteFinal.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente, Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });

        var licenca = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO licenca (id, id_cliente, id_cliente_final, id_aplicativo)
              VALUES (@Id, @Cliente, @ClienteFinal, @Aplicacao)",
            new
            {
                Id = licenca, Cliente = vendedor.Cliente,
                ClienteFinal = clienteFinal,
                Aplicacao = vendedor.Aplicacao,
            });
        return licenca;
    }

    private NpgsqlConnection Abrir()
    {
        var conn = new NpgsqlConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static string ReplaceDatabase(string connectionString, string database)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = database,
        };
        return builder.ConnectionString;
    }
}
