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
/// Cadastro de contrato (tarefas 1.1/1.2): decisão D1 (um contrato
/// por licença, para sempre), flag por vendedor (D7) e valor
/// calculado no servidor (D4).
/// </summary>
public class CriarContratoHandlerTests
{
    private readonly IContratoRepository _repo = Substitute.For<IContratoRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly CriarContratoHandler _handler;

    private static readonly Guid Vendedor = Guid.NewGuid();
    private static readonly Guid Licenca = Guid.NewGuid();

    public CriarContratoHandlerTests()
    {
        _handler = new CriarContratoHandler(_repo, _uow);
        _repo.ModuloFinanceiroAtivoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(true);
        _repo.BuscarLicencaDoVendedorAsync(Vendedor, Licenca, Arg.Any<CancellationToken>())
            .Returns(LicencaDisponivel(ativo: true));
        _repo.LicencaJaTemContratoAsync(Licenca, Arg.Any<CancellationToken>())
            .Returns(false);
        _repo.BuscarReguaGlobalAsync("anual", Arg.Any<CancellationToken>())
            .Returns(new ReguaSugestaoResult("anual", 15, 59, 60, 60));
        _repo.BuscarPorIdAsync(Vendedor, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Detalhe());
    }

    [Fact]
    public async Task Handle_FlagDesligada_ModuloInativoENadaGrava()
    {
        _repo.ModuloFinanceiroAtivoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(false);

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<CriarContratoResult.ModuloInativo>();
        await _repo.DidNotReceive().InserirContratoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Contrato>(),
            Arg.Any<string>(), Arg.Any<bool>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_LicencaDeOutroVendedor_NaoEncontrada()
    {
        // Isolamento por tenant: licença de outro vendedor não aparece.
        _repo.BuscarLicencaDoVendedorAsync(Vendedor, Licenca, Arg.Any<CancellationToken>())
            .Returns((LicencaDisponivelResult?)null);

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<CriarContratoResult.LicencaNaoEncontrada>();
    }

    [Fact]
    public async Task Handle_LicencaJaVinculada_Rejeita()
    {
        // D1: um contrato por licença, para sempre — mesmo cancelado.
        _repo.LicencaJaTemContratoAsync(Licenca, Arg.Any<CancellationToken>())
            .Returns(true);

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<CriarContratoResult.LicencaJaVinculada>();
    }

    [Fact]
    public async Task Handle_ComandoInvalido_NaoConsultaFlag()
    {
        var resultado = await _handler.HandleAsync(
            Comando() with { PrecoUnitarioCentavos = 0 });

        resultado.Should().BeOfType<CriarContratoResult.Invalido>();
        await _repo.DidNotReceive().ModuloFinanceiroAtivoAsync(
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Sucesso_ValorDoServidorReguaETrilhaNaTransacao()
    {
        Contrato? gravado = null;
        string? modoGravado = null;
        _repo.When(r => r.InserirContratoAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Contrato>(),
                Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                gravado = call.Arg<Contrato>();
                modoGravado = call.ArgAt<string>(3);
            });

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<CriarContratoResult.Sucesso>();
        gravado.Should().NotBeNull();
        // D4: 5 x R$ 50 x 12 meses com 10% = R$ 2.700,00 no servidor.
        gravado!.ValorPeriodoCentavos.Should().Be(270_000);
        gravado.ClienteNome.Should().Be("Empresa Cliente LTDA");
        gravado.LicencaId.Should().Be(Licenca);
        // E2 (tarefa 2.6): contrato novo sem escolha nasce com a
        // sugestão manual pré-selecionada.
        modoGravado.Should().Be("manual");

        // Régua do contrato a partir da sugestão global anual (0.1).
        await _repo.Received(1).InserirConfiguracaoReguaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            gravado.Id, Vendedor, "anual", 15, 59, 60, 60,
            90, 2m, 1m, Arg.Any<CancellationToken>());

        // D2: primeiro título automático ao salvar, na transação.
        await _repo.Received(1).InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Is<Titulo>(t => t.Numero == 1
                && t.Tipo == "periodo"
                && t.ValorCentavos == 270_000
                && t.Vencimento == new DateTime(2026, 12, 11)),
            Arg.Any<CancellationToken>());
        await _repo.Received(1).InserirEventoTrilhaTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            gravado.Id, Arg.Any<Guid>(), "titulo_gerado",
            Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());

        // Trilha na mesma transação: criação + vínculo da licença.
        await _repo.Received(1).InserirEventoTrilhaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            gravado.Id, "criacao", Arg.Any<string>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _repo.Received(1).InserirEventoTrilhaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            gravado.Id, "vinculo_licenca", Arg.Any<string>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _uow.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_PrimeiroTituloManual_NenhumTituloNasce()
    {
        // D2: escolha do vendedor de gerar manualmente depois.
        var resultado = await _handler.HandleAsync(
            Comando() with { GerarPrimeiroTituloAutomatico = false });

        resultado.Should().BeOfType<CriarContratoResult.Sucesso>();
        await _repo.DidNotReceive().InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Titulo>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_CorridaNoIndiceUnico_RollbackEJaVinculada()
    {
        _repo.InserirContratoAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Contrato>(),
                Arg.Any<string>(), Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new LicencaJaVinculadaException());

        var resultado = await _handler.HandleAsync(Comando());

        resultado.Should().BeOfType<CriarContratoResult.LicencaJaVinculada>();
        await _uow.Received(1).RollbackAsync(Arg.Any<CancellationToken>());
    }

    private static CriarContratoCommand Comando() => new(
        IdCliente: Vendedor,
        IdUsuario: Guid.NewGuid(),
        LicencaId: Licenca,
        Tipo: "assinatura",
        Periodicidade: "anual",
        DataInicio: new DateTime(2026, 12, 11),
        DiaVencimento: 11,
        PeriodoTesteDias: 7,
        TipoContagem: "usuario",
        QuantidadeContratada: 5,
        PrecoUnitarioCentavos: 5_000,
        DescontoPercentual: 10m,
        NumeroParcelas: null,
        ReferenciaFiscal: null,
        GerarPrimeiroTituloAutomatico: true,
        PoliticaPosQuitacao: "fim_vigencia_anterior",
        RegraAmpliacao: "proximo_titulo",
        RegraTransferencia: "transferencia_gratuita",
        PoliticaDevolucao: "proporcional",
        Regua: null);

    private static LicencaDisponivelResult LicencaDisponivel(bool ativo) => new(
        Id: Licenca,
        AplicativoTitulo: "ERP Teste",
        ClienteFinalId: Guid.NewGuid(),
        ClienteFinalRazaoSocial: "Empresa Cliente LTDA",
        ClienteFinalDocumento: "12.345.678/0001-90",
        ClienteFinalEmail: "contato@empresa.local",
        Ativo: ativo,
        TipoContagemSugerido: "usuario",
        QuantidadeSugerida: 5,
        VigenciaFim: null);

    private static ContratoDetalheResult Detalhe() => new(
        Id: Guid.NewGuid(),
        LicencaId: Licenca,
        ClienteFinalId: Guid.NewGuid(),
        ClienteNome: "Empresa Cliente LTDA",
        ClienteDocumento: "12.345.678/0001-90",
        ClienteContato: "contato@empresa.local",
        AplicativoTitulo: "ERP Teste",
        LicencaAtivo: true,
        LicencaVigenciaFim: null,
        Tipo: "assinatura",
        Periodicidade: "anual",
        CicloPorExtenso: "uma vez por ano, 1 cobrança por ano",
        TipoContagem: "usuario",
        QuantidadeContratada: 5,
        PrecoUnitarioCentavos: 5_000,
        DescontoPercentual: 10m,
        ValorPeriodoCentavos: 270_000,
        EquivalenteMensalCentavos: 22_500,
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
        ReguaDiasCarencia: 15,
        ReguaDiasAteRestrito: 59,
        ReguaDiasAteSuspensao: 60,
        ReguaPrazoXDias: 60,
        CriadoEm: DateTime.UtcNow);
}
