using System.Data;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;
using LicenciamentoSoftware.Domain.ValueObjects;
using NSubstitute;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Renegociação (tarefa 2.7, decisão E4) no handler: formas,
/// vencimento do acordo, perdão com motivo e teto nos encargos
/// abertos, composição incorporada fechando a conta e geração
/// do próximo título sem duplicar o período juntado. O ciclo
/// completo com banco real está em RenegociacaoFinanceiroTests.
/// Título mensal de R$ 270,00 vencido em 01/09/2026, registro
/// em 21/09 (20 dias: multa R$ 5,40 + juros R$ 1,80).
/// </summary>
public class RenegociacaoHandlerTests
{
    private readonly IContratoRepository _repo =
        Substitute.For<IContratoRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly RenegociarTituloHandler _handler;

    private static readonly Guid Vendedor = Guid.NewGuid();
    private static readonly Guid ContratoId = Guid.NewGuid();
    private static readonly Guid Licenca = Guid.NewGuid();
    private static readonly Guid TituloId = Guid.NewGuid();
    private static readonly DateTime Inicio = new(2026, 9, 1);
    private static readonly DateTime Registro = new(2026, 9, 21);

    public RenegociacaoHandlerTests()
    {
        _handler = new RenegociarTituloHandler(_repo, _uow);
        _repo.ModuloFinanceiroAtivoAsync(
                Vendedor, Arg.Any<CancellationToken>())
            .Returns(true);
        _repo.BuscarTituloDoVendedorAsync(
                Vendedor, TituloId, Arg.Any<CancellationToken>())
            .Returns(Titulo());
        _repo.BuscarPorIdAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe());
        _repo.ObterDadosEncargosTituloAsync(
                Vendedor, TituloId, Arg.Any<CancellationToken>())
            .Returns(new DadosEncargosTituloResult(
                TituloId, ContratoId, 1, 27_000, Inicio, "aberto",
                2m, 1m, []));
        _repo.ListarTitulosDoContratoAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloResult> { Titulo() });
        _repo.MarcarTituloRenegociadoAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                TituloId, Arg.Any<CancellationToken>())
            .Returns(true);
        _repo.ObterDadosReguaTransacaoAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new DadosReguaContratoResult(
                "ativo", 5, 14, 15, 15, 90, "manual", false,
                [
                    new TituloAbertoRegua(
                        Guid.NewGuid(), 1, new DateTime(2026, 10, 10),
                        27_720, "aberto"),
                ]));
    }

    [Fact]
    public async Task Reagendar_IncorporaEncargosEMarcaOriginal()
    {
        var gravados = CapturarTitulos();

        var resultado = await _handler.HandleAsync(
            Comando("reagendar", new DateTime(2026, 10, 10)),
            Registro);

        var sucesso = resultado.Should()
            .BeOfType<RenegociarTituloResult.Sucesso>().Subject.Resultado;
        sucesso.SaldoPrincipalCentavos.Should().Be(27_000);
        sucesso.MultaCentavos.Should().Be(540);
        sucesso.JurosCentavos.Should().Be(180);
        sucesso.EncargosIncorporadosCentavos.Should().Be(720);
        sucesso.ValorRenegociadoCentavos.Should().Be(27_720);
        sucesso.EstagioCalculadoApos.Should().Be(0);

        var acordo = gravados.Should().ContainSingle().Subject;
        acordo.Tipo.Should().Be("renegociacao");
        acordo.Numero.Should().Be(1);
        acordo.TituloOrigemId.Should().Be(TituloId);
        acordo.ValorCentavos.Should().Be(27_720);
        acordo.Vencimento.Should().Be(new DateTime(2026, 10, 10));
        acordo.PeriodoInicio.Should().Be(Inicio);
        acordo.PeriodoFim.Should().Be(new DateTime(2026, 9, 30));
        acordo.MesesFotografados.Should().Be(1);

        await _repo.Received(1).MarcarTituloRenegociadoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            TituloId, Arg.Any<CancellationToken>());
        await _repo.Received(1).InserirEventoTrilhaTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, TituloId, "renegociacao",
            Arg.Any<string>(), Arg.Any<Guid?>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _uow.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Parcelamento_RestoNaPrimeiraEVencimentosMensais()
    {
        var gravados = CapturarTitulos();

        var resultado = await _handler.HandleAsync(
            Comando("parcelamento", new DateTime(2026, 10, 10))
                with { NumeroParcelas = 2 },
            Registro);

        resultado.Should().BeOfType<RenegociarTituloResult.Sucesso>();
        gravados.Should().HaveCount(2);
        gravados.Select(t => t.ValorCentavos)
            .Should().Equal(13_860, 13_860);
        gravados.Select(t => t.Vencimento).Should().Equal(
            new DateTime(2026, 10, 10), new DateTime(2026, 11, 10));
        gravados.Select(t => t.Numero).Should().Equal(1, 2);
        gravados.Should().OnlyContain(t =>
            t.Tipo == "renegociacao" && t.TituloOrigemId == TituloId);
    }

    [Theory]
    [InlineData("forma_invalida", null, 0, null)]
    [InlineData("reagendar", null, 0, null)] // sem vencimento
    [InlineData("parcelamento", 1, 0, null)] // parcelas de menos
    [InlineData("reagendar", null, 720, null)] // perdão sem motivo
    [InlineData("reagendar", null, 721, "motivo")] // perdão acima dos encargos
    public async Task Validacoes_RecusamSemGravar(
        string forma, int? parcelas, long perdao, string? motivo)
    {
        var comando = Comando(
                forma,
                forma == "forma_invalida"
                    ? new DateTime(2026, 10, 10)
                    : forma == "parcelamento"
                        ? new DateTime(2026, 10, 10)
                        : forma == "reagendar" && perdao == 0
                            ? null
                            : new DateTime(2026, 10, 10))
            with
            {
                NumeroParcelas = parcelas,
                ValorPerdoadoCentavos = perdao,
                MotivoPerdao = motivo,
            };

        var resultado = await _handler.HandleAsync(comando, Registro);

        resultado.Should().BeOfType<RenegociarTituloResult.Invalido>();
        await _repo.DidNotReceive().InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Titulo>(), Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().MarcarTituloRenegociadoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VencimentoAnteriorAoRegistro_Recusa()
    {
        var resultado = await _handler.HandleAsync(
            Comando("reagendar", Registro.AddDays(-1)), Registro);

        var invalido = resultado.Should()
            .BeOfType<RenegociarTituloResult.Invalido>().Subject;
        invalido.Erros.Should().ContainSingle()
            .Which.Should().Contain("anterior a hoje");
    }

    [Fact]
    public async Task TituloJaRenegociado_MandaRenegociarOAcordo()
    {
        _repo.BuscarTituloDoVendedorAsync(
                Vendedor, TituloId, Arg.Any<CancellationToken>())
            .Returns(Titulo() with { Status = "renegociado" });

        var resultado = await _handler.HandleAsync(
            Comando("reagendar", new DateTime(2026, 10, 10)),
            Registro);

        var invalido = resultado.Should()
            .BeOfType<RenegociarTituloResult.Invalido>().Subject;
        invalido.Erros.Should().ContainSingle()
            .Which.Should().Contain("renegocie o título do acordo");
    }

    [Fact]
    public async Task JuncaoCompraUnica_Recusa()
    {
        _repo.BuscarPorIdAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with
            {
                Tipo = "compra_unica",
                Periodicidade = null,
                NumeroParcelas = 2,
            });

        var resultado = await _handler.HandleAsync(
            Comando("juncao", new DateTime(2026, 10, 10)), Registro);

        resultado.Should().BeOfType<RenegociarTituloResult.Invalido>();
    }

    [Fact]
    public void GerarProximo_DepoisDaJuncao_NaoDuplicaPeriodoJuntado()
    {
        // Original de setembro renegociado; acordo de junção
        // cobre setembro + outubro. O próximo título é o de
        // novembro, número 2 na sequência de período.
        var existentes = new List<TituloResult>
        {
            Titulo() with { Status = "renegociado" },
            Titulo() with
            {
                Id = Guid.NewGuid(),
                Numero = 1,
                Tipo = "renegociacao",
                ValorCentavos = 54_720,
                Vencimento = new DateTime(2026, 10, 10),
                PeriodoFim = new DateTime(2026, 10, 31),
                MesesFotografados = 2,
                TituloOrigemId = TituloId,
            },
        };
        var contrato = new ContratoParaTitulo(
            ContratoId, "assinatura", "mensal", 3, 10_000, 10m,
            Inicio, 1, null, "ativo");

        var (titulos, erro) = GeracaoTitulos.MontarProximos(
            contrato, existentes, new DateTime(2026, 11, 1));

        erro.Should().BeNull();
        var proximo = titulos.Should().ContainSingle().Subject;
        proximo.Tipo.Should().Be("periodo");
        proximo.Numero.Should().Be(2);
        proximo.PeriodoInicio.Should().Be(new DateTime(2026, 11, 1));
        proximo.PeriodoFim.Should().Be(new DateTime(2026, 11, 30));
    }

    [Fact]
    public void SituacaoExibida_RenegociadoEhStatusGravado()
    {
        Domain.Entities.Titulo.SituacaoExibida(
                "renegociado", Inicio, Registro)
            .Should().Be("renegociado");
    }

    private List<Titulo> CapturarTitulos()
    {
        var gravados = new List<Titulo>();
        _repo.When(r => r.InserirTituloAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Titulo>(), Arg.Any<CancellationToken>()))
            .Do(call => gravados.Add(call.Arg<Titulo>()));
        return gravados;
    }

    private static RenegociarTituloCommand Comando(
        string forma, DateTime? vencimento) => new(
        IdCliente: Vendedor,
        IdUsuario: null,
        TituloId: TituloId,
        Forma: forma,
        Vencimento: vencimento);

    private static TituloResult Titulo() => new(
        Id: TituloId,
        ContratoId: ContratoId,
        ClienteNome: "Empresa Cliente LTDA",
        AplicativoTitulo: "ERP Teste",
        Numero: 1,
        Tipo: "periodo",
        ValorCentavos: 27_000,
        SaldoCentavos: 27_000,
        Vencimento: Inicio,
        PeriodoInicio: Inicio,
        PeriodoFim: new DateTime(2026, 9, 30),
        Status: "aberto",
        SituacaoExibida: "vencido",
        QuantidadeFotografada: 3,
        PrecoUnitarioCentavos: 10_000,
        MesesFotografados: 1,
        DescontoPercentual: 10m,
        CriadoEm: Inicio);

    private static ContratoDetalheResult Detalhe() => new(
        Id: ContratoId,
        LicencaId: Licenca,
        ClienteFinalId: Guid.NewGuid(),
        ClienteNome: "Empresa Cliente LTDA",
        ClienteDocumento: "12.345.678/0001-90",
        ClienteContato: "contato@empresa.local",
        AplicativoTitulo: "ERP Teste",
        LicencaAtivo: true,
        LicencaVigenciaFim: new DateTime(2026, 9, 8),
        Tipo: "assinatura",
        Periodicidade: "mensal",
        CicloPorExtenso: "todo mês, 12 cobranças por ano",
        TipoContagem: "usuario",
        QuantidadeContratada: 3,
        PrecoUnitarioCentavos: 10_000,
        DescontoPercentual: 10m,
        ValorPeriodoCentavos: 27_000,
        EquivalenteMensalCentavos: 27_000,
        DataInicio: Inicio,
        DiaVencimento: 1,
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
        CriadoEm: Inicio);
}
