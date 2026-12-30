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
/// Régua de inadimplência (spec Fase 2, tarefa 2.1, testes
/// T2.1.1 a T2.1.3): estágio sempre calculado na leitura
/// (decisão E1) dos títulos abertos e dos prazos vigentes do
/// contrato, com data de referência injetada — datas fixas no
/// passado, sem depender do relógio da máquina. Contrato
/// mensal de R$ 270,00 com início e vencimento em 01/09/2026
/// e prazos da sugestão 0.1 (carência 5, restrito até 14,
/// suspensão 15, cancelamento 90 — decisão E5).
///
/// Pré-requisito: PostgreSQL acessível via variável de ambiente
///   ConnectionStrings__DefaultConnection (mesmo padrão dos
///   demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class ReguaInadimplenciaTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Inicio = new(2026, 9, 1);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public ReguaInadimplenciaTests()
    {
        var baseConn = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase = $"licenciamento_regua_{Guid.NewGuid():N}";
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

    // T2.1.1 — o mesmo contrato atravessa as faixas conforme a
    // data de referência anda; nada é gravado nem editado.
    [Fact]
    public async Task T211_EstagioCalculadoNaLeitura_PercorreAsFaixas()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);

        (await ReguaAsync(vendedor.Cliente, contrato.Id, Inicio))
            .Estagio.Should().Be(0);
        (await ReguaAsync(vendedor.Cliente, contrato.Id, Inicio.AddDays(1)))
            .Estagio.Should().Be(1);
        (await ReguaAsync(vendedor.Cliente, contrato.Id, Inicio.AddDays(2)))
            .Estagio.Should().Be(2);
        (await ReguaAsync(vendedor.Cliente, contrato.Id, Inicio.AddDays(5)))
            .Estagio.Should().Be(2);
        (await ReguaAsync(vendedor.Cliente, contrato.Id, Inicio.AddDays(6)))
            .Estagio.Should().Be(3);

        var suspensa = await ReguaAsync(
            vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        suspensa.Estagio.Should().Be(4);
        suspensa.StatusFinanceiro.Should().Be("suspensa");
        suspensa.DiasAtraso.Should().Be(15);
        suspensa.SaldoTituloQueMandaCentavos.Should().Be(27_000);
        suspensa.VencimentoTituloQueManda.Should().Be(Inicio);
        suspensa.ProximoEstagio.Should().Be(5);
        suspensa.ProximoMarcoEm.Should().Be(Inicio.AddDays(90));
        // Prazos vigentes que produziram o cálculo, com as
        // sugestões: cancelamento 90 (E5), modo histórico
        // manual gravado no contrato novo e adiamento de fim
        // de semana desligado (E7). Calculado 4 antes do job
        // da 5.4: aplicado fica em tolerância, sem aguardar
        // clique (H2).
        suspensa.DiasCarencia.Should().Be(5);
        suspensa.DiasAteSuspensao.Should().Be(15);
        suspensa.PrazoXDias.Should().Be(15);
        suspensa.DiasAteCancelamento.Should().Be(90);
        suspensa.ModoAplicacaoEstagios.Should().Be("manual");
        suspensa.EstagioAplicado.Should().Be(2);
        suspensa.AguardandoConfirmacao.Should().BeFalse();
        suspensa.AdiarEfeitoFimSemana.Should().BeFalse();

        (await ReguaAsync(vendedor.Cliente, contrato.Id, Inicio.AddDays(89)))
            .Estagio.Should().Be(4);
        (await ReguaAsync(vendedor.Cliente, contrato.Id, Inicio.AddDays(90)))
            .Estagio.Should().Be(5);
    }

    // T2.1.2 — mudar o prazo no contrato (versão nova da régua)
    // recalcula o estágio sem editar a licença e sem afetar
    // outro contrato do mesmo vendedor.
    [Fact]
    public async Task T212_MudarPrazoNoContrato_RecalculaSemEditarLicenca()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var outro = await CriarContratoMensalAsync(conn, vendedor);

        var referencia = Inicio.AddDays(15);
        (await ReguaAsync(vendedor.Cliente, contrato.Id, referencia))
            .Estagio.Should().Be(4);

        // Vendedor alonga a suspensão deste contrato para 30
        // dias: versão nova da configuracao_regua, como manda o
        // versionamento da V012.
        conn.Execute(
            @"INSERT INTO configuracao_regua
                  (contrato_id, id_cliente, periodicidade, dias_carencia,
                   dias_ate_restrito, dias_ate_suspensao, prazo_x_dias,
                   dias_ate_cancelamento, vigencia_inicio)
              VALUES (@Contrato, @Cliente, 'mensal', 5, 29, 30, 30, 90,
                      CURRENT_DATE)",
            new { Contrato = contrato.Id, Cliente = vendedor.Cliente });

        var recalculada = await ReguaAsync(
            vendedor.Cliente, contrato.Id, referencia);
        recalculada.Estagio.Should().Be(3);
        recalculada.DiasAteSuspensao.Should().Be(30);
        recalculada.ProximoMarcoEm.Should().Be(Inicio.AddDays(30));

        // O outro contrato continua nos prazos dele.
        (await ReguaAsync(vendedor.Cliente, outro.Id, referencia))
            .Estagio.Should().Be(4);
    }

    // T2.1.3 — baixa parcial não zera o relógio; o título mais
    // antigo em aberto manda mesmo com título novo vencido;
    // compra única quitada nunca entra na régua.
    [Fact]
    public async Task T213_ParcialNaoZera_MaisAntigoManda_CompraUnicaQuitadaFora()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var titulos = await TitulosDoContratoAsync(vendedor.Cliente, contrato.Id);
        var primeiro = titulos[0];

        // Baixa parcial de R$ 100,00 um dia após o vencimento:
        // saldo cai, estágio não. Com encargos (tarefa 2.2,
        // decisão E3), a parcial abate juros de 1 dia (R$ 0,09)
        // e multa (R$ 5,40) antes do principal: principal
        // abatido R$ 94,51, saldo de principal R$ 175,49.
        var baixa = await BaixarAsync(
            vendedor.Cliente, primeiro.Id, 10_000, Inicio.AddDays(1));
        baixa.Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        var aposParcial = await ReguaAsync(
            vendedor.Cliente, contrato.Id, Inicio.AddDays(15));
        aposParcial.Estagio.Should().Be(4);
        aposParcial.DiasAtraso.Should().Be(15);
        aposParcial.SaldoTituloQueMandaCentavos.Should().Be(17_549);
        aposParcial.TituloQueMandaId.Should().Be(primeiro.Id);

        // Segundo título gerado e também vencido: quem manda
        // continua sendo o mais antigo.
        var geracao = await GerarProximoTituloAsync(
            vendedor.Cliente, contrato.Id, Inicio.AddMonths(1));
        geracao.Should().BeOfType<GerarProximoTituloResult.Sucesso>();

        var comDoisVencidos = await ReguaAsync(
            vendedor.Cliente, contrato.Id, Inicio.AddDays(49));
        comDoisVencidos.TituloQueMandaId.Should().Be(primeiro.Id);
        comDoisVencidos.DiasAtraso.Should().Be(49);
        comDoisVencidos.Estagio.Should().Be(4);

        // Compra única quitada: fora da régua para sempre.
        var compraUnica = await CriarCompraUnicaAsync(conn, vendedor);
        var parcelas = await TitulosDoContratoAsync(
            vendedor.Cliente, compraUnica.Id);
        var quitacao = await BaixarAsync(
            vendedor.Cliente, parcelas[0].Id,
            parcelas[0].ValorCentavos, Inicio);
        quitacao.Should().BeOfType<RegistrarBaixaResult.Sucesso>();

        var foraDaRegua = await ReguaAsync(
            vendedor.Cliente, compraUnica.Id, Inicio.AddDays(200));
        foraDaRegua.Estagio.Should().Be(0);
        foraDaRegua.StatusContrato.Should().Be("encerrado");
        foraDaRegua.TituloQueMandaId.Should().BeNull();
    }

    // Contrato de outro vendedor, com ou sem flag:
    // não encontrado, sem vazar estágio.
    [Fact]
    public async Task OutroVendedor_NaoVazaRegua_FlagDesligadaNaoMuda()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var semFlag = SemearVendedor(conn, moduloAtivo: false);
        var outroVendedor = SemearVendedor(conn, moduloAtivo: true);

        var handler = new ObterReguaContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));

        // Sem controle de flag: contrato alheio é não
        // encontrado, com ou sem flag.
        (await handler.HandleAsync(
                semFlag.Cliente, contrato.Id, Inicio.AddDays(15)))
            .Should().BeOfType<ObterReguaResult.NaoEncontrado>();
        (await handler.HandleAsync(
                outroVendedor.Cliente, contrato.Id, Inicio.AddDays(15)))
            .Should().BeOfType<ObterReguaResult.NaoEncontrado>();
    }

    private async Task<ReguaContratoResult> ReguaAsync(
        Guid vendedor, Guid contratoId, DateTime referencia)
    {
        var handler = new ObterReguaContratoHandler(
            new ContratoRepository(new DbConnectionFactory(_connectionString)));
        var resultado = await handler.HandleAsync(
            vendedor, contratoId, referencia);
        return resultado.Should()
            .BeOfType<ObterReguaResult.Sucesso>().Subject.Regua;
    }

    private async Task<ContratoDetalheResult> CriarContratoMensalAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 3);
        return await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "assinatura",
            Periodicidade: "mensal",
            DataInicio: Inicio,
            DiaVencimento: 1,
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
    }

    private async Task<ContratoDetalheResult> CriarCompraUnicaAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var licenca = SemearLicenca(conn, vendedor);
        SemearQuantidadeLicenca(conn, licenca, quantidade: 3);
        return await CriarContratoAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: licenca,
            Tipo: "compra_unica",
            Periodicidade: null,
            DataInicio: Inicio,
            DiaVencimento: 1,
            PeriodoTesteDias: 7,
            TipoContagem: "usuario",
            QuantidadeContratada: 3,
            PrecoUnitarioCentavos: 10_000,
            DescontoPercentual: 10m,
            NumeroParcelas: 1,
            ReferenciaFiscal: null,
            GerarPrimeiroTituloAutomatico: true,
            PoliticaPosQuitacao: "fim_vigencia_anterior",
            RegraAmpliacao: "proximo_titulo",
            RegraTransferencia: "transferencia_gratuita",
            PoliticaDevolucao: "proporcional",
            Regua: null));
    }

    private async Task<ContratoDetalheResult> CriarContratoAsync(
        CriarContratoCommand comando)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(comando);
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

    private async Task<GerarProximoTituloResult> GerarProximoTituloAsync(
        Guid vendedor, Guid contratoId, DateTime vencimento)
    {
        var factory = new DbConnectionFactory(_connectionString);
        using var uow = new UnitOfWork(factory);
        var handler = new GerarProximoTituloHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(new GerarProximoTituloCommand(
            vendedor, null, contratoId, vencimento));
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

    private static void SemearQuantidadeLicenca(
        NpgsqlConnection conn, Guid licencaId, int quantidade)
    {
        conn.Execute(
            @"INSERT INTO licenca_usuarios (licenca_id, quantidade_maxima)
              VALUES (@Licenca, @Quantidade)",
            new { Licenca = licencaId, Quantidade = quantidade });
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn, bool moduloAtivo)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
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

    private static string ReplaceDatabase(string connectionString, string newDatabase)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = newDatabase,
        };
        return builder.ConnectionString;
    }
}
