using System.Data;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;
using NSubstitute;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Baixa manual e estorno (tarefa 1.4, decisões D5/D7): flag por
/// vendedor, título de outro vendedor invisível, forma da lista
/// fechada, data futura rejeitada, excesso rejeitado limpo,
/// parcial não estende, quitação estende um período e estorno
/// com motivo recalcula a vigência.
/// </summary>
public class BaixaHandlerTests
{
    private readonly IContratoRepository _repo = Substitute.For<IContratoRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly RegistrarBaixaHandler _baixar;
    private readonly EstornarBaixaHandler _estornar;

    private static readonly Guid Vendedor = Guid.NewGuid();
    private static readonly Guid ContratoId = Guid.NewGuid();
    private static readonly Guid Licenca = Guid.NewGuid();
    private static readonly Guid TituloId = Guid.NewGuid();
    private static readonly Guid BaixaId = Guid.NewGuid();

    public BaixaHandlerTests()
    {
        _baixar = new RegistrarBaixaHandler(_repo, _uow);
        _estornar = new EstornarBaixaHandler(_repo, _uow);
        _repo.ModuloFinanceiroAtivoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(true);
        _repo.BuscarTituloDoVendedorAsync(
                Vendedor, TituloId, Arg.Any<CancellationToken>())
            .Returns(Titulo());
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe());
        // Encargos da E3 com os percentuais da sugestão; a baixa
        // dos testes é no dia do vencimento, sem atraso — a
        // composição é só o principal e as asserções da 1.4
        // seguem valendo.
        _repo.ObterDadosEncargosTituloAsync(
                Vendedor, TituloId, Arg.Any<CancellationToken>())
            .Returns(new DadosEncargosTituloResult(
                TituloId, ContratoId, 1, 20_000,
                new DateTime(2026, 12, 11), "aberto",
                2m, 1m, []));
        _repo.InserirBaixaAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<long>(),
                Arg.Any<DateTime>(), Arg.Any<string?>(), Arg.Any<string>(),
                Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<Guid?>(),
                Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<long?>(),
                Arg.Any<CancellationToken>())
            .Returns(BaixaId);
        // Estorno espelha transação/diferença da baixa
        // original (4.5, G5): sobrecarga nova.
        _repo.InserirBaixaAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<long>(),
                Arg.Any<DateTime>(), Arg.Any<string?>(), Arg.Any<string>(),
                Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<Guid?>(),
                Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<long?>(),
                Arg.Any<string?>(), Arg.Any<long>(),
                Arg.Any<CancellationToken>())
            .Returns(BaixaId);
        _repo.BuscarBaixaDoVendedorAsync(
                Vendedor, BaixaId, Arg.Any<CancellationToken>())
            .Returns(Baixa());
        _repo.ListarTitulosQuitadosAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloQuitado>());
    }

    [Fact]
    public async Task Baixa_FlagDesligada_ModuloInativoENadaGrava()
    {
        _repo.ModuloFinanceiroAtivoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(false);

        var resultado = await _baixar.HandleAsync(ComandoBaixa(20_000));

        resultado.Should().BeOfType<RegistrarBaixaResult.ModuloInativo>();
        await _repo.DidNotReceive().InserirBaixaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<long>(),
            Arg.Any<DateTime>(), Arg.Any<string?>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<Guid?>(),
            Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<long?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Baixa_TituloDeOutroVendedor_NaoEncontrado()
    {
        _repo.BuscarTituloDoVendedorAsync(
                Vendedor, TituloId, Arg.Any<CancellationToken>())
            .Returns((TituloResult?)null);

        var resultado = await _baixar.HandleAsync(ComandoBaixa(20_000));

        resultado.Should().BeOfType<RegistrarBaixaResult.NaoEncontrado>();
    }

    [Theory]
    [InlineData("pix")]        // fora da lista fechada da D5
    [InlineData("")]
    public async Task Baixa_FormaForaDaListaFechada_Invalido(string forma)
    {
        var resultado = await _baixar.HandleAsync(
            ComandoBaixa(20_000) with { FormaRecebimento = forma });

        resultado.Should().BeOfType<RegistrarBaixaResult.Invalido>();
    }

    [Fact]
    public async Task Baixa_DataFutura_Invalido()
    {
        var resultado = await _baixar.HandleAsync(
            ComandoBaixa(20_000) with
            {
                DataBaixa = DateTime.UtcNow.Date.AddDays(1),
            });

        resultado.Should().BeOfType<RegistrarBaixaResult.Invalido>();
    }

    [Fact]
    public async Task Baixa_AcimaDoSaldo_InvalidoSemGravar()
    {
        var resultado = await _baixar.HandleAsync(ComandoBaixa(20_001));

        var invalido = resultado.Should()
            .BeOfType<RegistrarBaixaResult.Invalido>().Subject;
        invalido.Erros.Should().ContainSingle()
            .Which.Should().Contain("saldo");
        await _repo.DidNotReceive().InserirBaixaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<long>(),
            Arg.Any<DateTime>(), Arg.Any<string?>(), Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<Guid?>(),
            Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<long?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Baixa_TriggerRejeita_ViraInvalidoComRollback()
    {
        _repo.InserirBaixaAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<long>(),
                Arg.Any<DateTime>(), Arg.Any<string?>(), Arg.Any<string>(),
                Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<Guid?>(),
                Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<long?>(),
                Arg.Any<CancellationToken>())
            .Returns<Guid>(_ => throw new BaixaRejeitadaException(
                "Valor acima do saldo do título. Excedente não vira baixa."));

        var resultado = await _baixar.HandleAsync(ComandoBaixa(20_000));

        resultado.Should().BeOfType<RegistrarBaixaResult.Invalido>();
        await _uow.Received(1).RollbackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task BaixaParcial_NaoEstendeVigencia()
    {
        // Nenhum título quitado depois da parcial: vigência segue
        // só o teste declarado (11/12 + 7 = 18/12).
        var resultado = await _baixar.HandleAsync(ComandoBaixa(5_000));

        var sucesso = resultado.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>().Subject;
        sucesso.Resultado.QuitouTitulo.Should().BeFalse();
        sucesso.Resultado.VigenciaFim.Should().Be(new DateTime(2026, 12, 18));
    }

    [Fact]
    public async Task BaixaQueQuita_EstendeUmPeriodoEGravaTrilha()
    {
        _repo.ListarTitulosQuitadosAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloQuitado>
            {
                new(1, new DateTime(2026, 12, 11)),
            });

        var resultado = await _baixar.HandleAsync(ComandoBaixa(20_000));

        var sucesso = resultado.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>().Subject;
        sucesso.Resultado.QuitouTitulo.Should().BeTrue();
        sucesso.Resultado.VigenciaFim.Should().Be(new DateTime(2027, 1, 18));
        await _repo.Received(1).InserirEventoTrilhaTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, TituloId, "baixa", Arg.Any<string>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        await _repo.Received(1).InserirEventoTrilhaTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, TituloId, "quitacao", Arg.Any<string>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        await _repo.Received(1).AtualizarVigenciaLicencaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Licenca, new DateTime(2026, 12, 11), new DateTime(2027, 1, 18),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Estorno_SemMotivo_Invalido()
    {
        var resultado = await _estornar.HandleAsync(
            new EstornarBaixaCommand(Vendedor, Guid.NewGuid(), BaixaId, "  "));

        resultado.Should().BeOfType<EstornarBaixaResult.Invalido>();
    }

    [Fact]
    public async Task Estorno_BaixaJaEstornada_Invalido()
    {
        _repo.ListarBaixasDoTituloAsync(
                Vendedor, TituloId, Arg.Any<CancellationToken>())
            .Returns(new List<BaixaResult>
            {
                Baixa(),
                Baixa() with
                {
                    Id = Guid.NewGuid(), Tipo = "estorno",
                    ValorCentavos = -20_000, EstornoDeId = BaixaId,
                },
            });

        var resultado = await _estornar.HandleAsync(
            new EstornarBaixaCommand(
                Vendedor, Guid.NewGuid(), BaixaId, "lançado em duplicidade"));

        resultado.Should().BeOfType<EstornarBaixaResult.Invalido>();
    }

    [Fact]
    public async Task Estorno_RecalculaVigenciaSemOTituloQuitado()
    {
        _repo.ListarBaixasDoTituloAsync(
                Vendedor, TituloId, Arg.Any<CancellationToken>())
            .Returns(new List<BaixaResult> { Baixa() });
        // Depois do estorno nenhum título segue quitado.
        _repo.ListarTitulosQuitadosAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloQuitado>());

        var resultado = await _estornar.HandleAsync(
            new EstornarBaixaCommand(
                Vendedor, Guid.NewGuid(), BaixaId, "valor lançado errado"));

        var sucesso = resultado.Should()
            .BeOfType<EstornarBaixaResult.Sucesso>().Subject;
        sucesso.Resultado.VigenciaFim.Should().Be(new DateTime(2026, 12, 18));
        await _repo.Received(1).InserirBaixaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            TituloId, "estorno", -20_000,
            Arg.Any<DateTime>(), Arg.Any<string?>(), "manual",
            "valor lançado errado", Arg.Any<Guid?>(), BaixaId,
            Arg.Any<long?>(), Arg.Any<long?>(), Arg.Any<long?>(),
            Arg.Any<string?>(), Arg.Any<long>(),
            Arg.Any<CancellationToken>());
    }

    private static RegistrarBaixaCommand ComandoBaixa(long valorCentavos) => new(
        IdCliente: Vendedor,
        IdUsuario: Guid.NewGuid(),
        TituloId: TituloId,
        DataBaixa: new DateTime(2026, 12, 11),
        ValorCentavos: valorCentavos,
        FormaRecebimento: "pix_manual",
        Observacao: null);

    private static TituloResult Titulo() => new(
        Id: TituloId,
        ContratoId: ContratoId,
        ClienteNome: "Empresa Cliente LTDA",
        AplicativoTitulo: "ERP Teste",
        Numero: 1,
        Tipo: "periodo",
        ValorCentavos: 20_000,
        SaldoCentavos: 20_000,
        Vencimento: new DateTime(2026, 12, 11),
        PeriodoInicio: new DateTime(2026, 12, 11),
        PeriodoFim: new DateTime(2027, 1, 10),
        Status: "aberto",
        SituacaoExibida: "a_vencer",
        QuantidadeFotografada: 2,
        PrecoUnitarioCentavos: 10_000,
        MesesFotografados: 1,
        DescontoPercentual: 0,
        CriadoEm: DateTime.UtcNow);

    private static BaixaResult Baixa() => new(
        Id: BaixaId,
        TituloId: TituloId,
        ContratoId: ContratoId,
        Tipo: "baixa",
        ValorCentavos: 20_000,
        DataBaixa: DateTime.UtcNow.Date,
        FormaRecebimento: "pix_manual",
        Origem: "manual",
        Observacao: null,
        RegistradoPor: null,
        EstornoDeId: null,
        CriadoEm: DateTime.UtcNow);

    private static ContratoDetalheResult Detalhe() => new(
        Id: ContratoId,
        LicencaId: Licenca,
        ClienteFinalId: Guid.NewGuid(),
        ClienteNome: "Empresa Cliente LTDA",
        ClienteDocumento: "12.345.678/0001-90",
        ClienteContato: "contato@empresa.local",
        AplicativoTitulo: "ERP Teste",
        LicencaAtivo: true,
        LicencaVigenciaFim: new DateTime(2026, 12, 18),
        Tipo: "assinatura",
        Periodicidade: "mensal",
        CicloPorExtenso: "todo mês, 12 cobranças por ano",
        TipoContagem: "usuario",
        QuantidadeContratada: 2,
        PrecoUnitarioCentavos: 10_000,
        DescontoPercentual: 0,
        ValorPeriodoCentavos: 20_000,
        EquivalenteMensalCentavos: 20_000,
        DataInicio: new DateTime(2026, 12, 11),
        DiaVencimento: 11,
        PeriodoTesteDias: 7,
        NumeroParcelas: null,
        GerarPrimeiroTituloAutomatico: true,
        PoliticaPosQuitacao: "fim_vigencia_anterior",
        RegraAmpliacao: "proximo_titulo",
        RegraTransferencia: "transferencia_gratuita",
        PoliticaDevolucao: "proporcional",
        ReferenciaFiscal: null,
        Status: "ativo",
        ReguaDiasCarencia: 5,
        ReguaDiasAteRestrito: 14,
        ReguaDiasAteSuspensao: 15,
        ReguaPrazoXDias: 15,
        CriadoEm: DateTime.UtcNow);
}
