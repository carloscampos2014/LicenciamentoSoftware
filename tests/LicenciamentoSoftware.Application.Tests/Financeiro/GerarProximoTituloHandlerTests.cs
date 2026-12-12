using System.Data;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;
using NSubstitute;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Geração do próximo título (tarefa 1.3, decisões D2/D3/D4/D7):
/// um período por vez, vencimento do vendedor, flag por vendedor,
/// contrato de outro vendedor invisível, cancelado não gera e
/// compra única com títulos não tem próximo título.
/// </summary>
public class GerarProximoTituloHandlerTests
{
    private readonly IContratoRepository _repo = Substitute.For<IContratoRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly GerarProximoTituloHandler _handler;

    private static readonly Guid Vendedor = Guid.NewGuid();
    private static readonly Guid ContratoId = Guid.NewGuid();
    private static readonly Guid Licenca = Guid.NewGuid();

    public GerarProximoTituloHandlerTests()
    {
        _handler = new GerarProximoTituloHandler(_repo, _uow);
        _repo.ModuloFinanceiroAtivoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(true);
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe());
        _repo.ListarTitulosDoContratoAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloResult>());
    }

    [Fact]
    public async Task Handle_FlagDesligada_ModuloInativoENadaGrava()
    {
        _repo.ModuloFinanceiroAtivoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(false);

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<GerarProximoTituloResult.ModuloInativo>();
        await _repo.DidNotReceive().InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Titulo>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ContratoDeOutroVendedor_NaoEncontrado()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns((ContratoDetalheResult?)null);

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<GerarProximoTituloResult.NaoEncontrado>();
    }

    [Fact]
    public async Task Handle_ContratoCancelado_InvalidoENadaGrava()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with { Status = "cancelado" });

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<GerarProximoTituloResult.Invalido>();
        await _repo.DidNotReceive().InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Titulo>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_SemTitulos_GeraPrimeiroComVencimentoDoVendedor()
    {
        Titulo? gravado = null;
        _repo.When(r => r.InserirTituloAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Titulo>(), Arg.Any<CancellationToken>()))
            .Do(call => gravado = call.Arg<Titulo>());

        var resultado = await _handler.HandleAsync(
            Comando() with { Vencimento = new DateTime(2026, 12, 20) });

        resultado.Should().BeOfType<GerarProximoTituloResult.Sucesso>();
        gravado.Should().NotBeNull();
        gravado!.Numero.Should().Be(1);
        gravado.Tipo.Should().Be("periodo");
        // D4: 2 x R$ 100 x 1 mês sem desconto, fotografado.
        gravado.ValorCentavos.Should().Be(20_000);
        gravado.QuantidadeFotografada.Should().Be(2);
        gravado.PrecoUnitarioCentavos.Should().Be(10_000);
        gravado.MesesFotografados.Should().Be(1);
        // D3: vencimento escolhido pelo vendedor, fora do dia 11.
        gravado.Vencimento.Should().Be(new DateTime(2026, 12, 20));
        gravado.PeriodoInicio.Should().Be(new DateTime(2026, 12, 11));
        gravado.PeriodoFim.Should().Be(new DateTime(2027, 1, 10));

        await _repo.Received(1).InserirEventoTrilhaTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, gravado.Id, "titulo_gerado",
            Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        await _uow.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ComTituloExistente_GeraPeriodoSeguinte()
    {
        _repo.ListarTitulosDoContratoAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloResult> { TituloExistente() });
        Titulo? gravado = null;
        _repo.When(r => r.InserirTituloAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Titulo>(), Arg.Any<CancellationToken>()))
            .Do(call => gravado = call.Arg<Titulo>());

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<GerarProximoTituloResult.Sucesso>();
        gravado.Should().NotBeNull();
        gravado!.Numero.Should().Be(2);
        gravado.PeriodoInicio.Should().Be(new DateTime(2027, 1, 11));
        // Sem escolha do vendedor: dia do contrato no mês do período.
        gravado.Vencimento.Should().Be(new DateTime(2027, 1, 11));
    }

    [Fact]
    public async Task Handle_CompraUnicaComTitulos_Invalido()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with
            {
                Tipo = "compra_unica",
                Periodicidade = null,
                NumeroParcelas = 3,
            });
        _repo.ListarTitulosDoContratoAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloResult>
            {
                TituloExistente() with { Tipo = "parcela_compra_unica" },
            });

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<GerarProximoTituloResult.Invalido>();
        await _repo.DidNotReceive().InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Titulo>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_CompraUnicaSemTitulos_GeraTodasParcelas()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with
            {
                Tipo = "compra_unica",
                Periodicidade = null,
                NumeroParcelas = 3,
                QuantidadeContratada = 1,
                PrecoUnitarioCentavos = 10_001,
            });
        var gravados = new List<Titulo>();
        _repo.When(r => r.InserirTituloAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Titulo>(), Arg.Any<CancellationToken>()))
            .Do(call => gravados.Add(call.Arg<Titulo>()));

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<GerarProximoTituloResult.Sucesso>();
        gravados.Should().HaveCount(3);
        gravados.Sum(t => t.ValorCentavos).Should().Be(10_001);
        gravados[0].ValorCentavos.Should().Be(3_335);
        gravados.Select(t => t.Vencimento).Should().Equal(
            new DateTime(2026, 12, 11),
            new DateTime(2027, 1, 11),
            new DateTime(2027, 2, 11));
    }

    [Fact]
    public async Task Handle_CorridaNaUnicidade_RollbackEJaGerado()
    {
        _repo.InserirTituloAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Titulo>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new TituloJaGeradoException());

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<GerarProximoTituloResult.JaGerado>();
        await _uow.Received(1).RollbackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public void SituacaoExibida_A_VencerVencidoSemRenegociado()
    {
        var hoje = new DateTime(2026, 12, 11);
        Titulo.SituacaoExibida("aberto", hoje, hoje).Should().Be("a_vencer");
        Titulo.SituacaoExibida("aberto", hoje.AddDays(1), hoje)
            .Should().Be("a_vencer");
        Titulo.SituacaoExibida("aberto", hoje.AddDays(-1), hoje)
            .Should().Be("vencido");
        Titulo.SituacaoExibida("baixado", hoje.AddDays(-30), hoje)
            .Should().Be("baixado");
        Titulo.SituacaoExibida("cancelado", hoje.AddDays(-30), hoje)
            .Should().Be("cancelado");
    }

    private static GerarProximoTituloCommand Comando() => new(
        IdCliente: Vendedor,
        IdUsuario: Guid.NewGuid(),
        ContratoId: ContratoId,
        Vencimento: null);

    private static ContratoDetalheResult Detalhe() => new(
        Id: ContratoId,
        LicencaId: Licenca,
        ClienteFinalId: Guid.NewGuid(),
        ClienteNome: "Empresa Cliente LTDA",
        ClienteDocumento: "12.345.678/0001-90",
        ClienteContato: "contato@empresa.local",
        AplicativoTitulo: "ERP Teste",
        LicencaAtivo: true,
        LicencaVigenciaFim: null,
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

    private static TituloResult TituloExistente() => new(
        Id: Guid.NewGuid(),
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
}
