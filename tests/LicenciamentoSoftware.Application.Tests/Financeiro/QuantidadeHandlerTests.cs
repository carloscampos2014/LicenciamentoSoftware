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
/// Ampliação e redução de quantidade (tarefa 1.5, decisões
/// 0.3/D6/D7): ampliação libera uso na hora e a cobrança segue a
/// regra gravada (A2 próximo título, A1 pro-rata dos dias
/// restantes); redução fica pendente até o próximo título;
/// compra única amplia como nova compra do delta e não reduz.
/// </summary>
public class QuantidadeHandlerTests
{
    private readonly IContratoRepository _repo = Substitute.For<IContratoRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly AlterarQuantidadeHandler _handler;

    private static readonly Guid Vendedor = Guid.NewGuid();
    private static readonly Guid ContratoId = Guid.NewGuid();
    private static readonly Guid Licenca = Guid.NewGuid();
    private static readonly DateTime Inicio = new(2026, 12, 11);

    public QuantidadeHandlerTests()
    {
        _handler = new AlterarQuantidadeHandler(_repo, _uow);
        _repo.ModuloFinanceiroAtivoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(true);
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe());
        _repo.ListarTitulosDoContratoAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloResult> { TituloPeriodo() });
    }

    [Fact]
    public async Task Handle_FlagDesligada_ModuloInativoENadaGrava()
    {
        _repo.ModuloFinanceiroAtivoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(false);

        var resultado = await _handler.HandleAsync(Comando(8));

        resultado.Should().BeOfType<AlterarQuantidadeResult.ModuloInativo>();
        await _repo.DidNotReceive().AtualizarQuantidadeContratoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<long>(),
            Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_ContratoDeOutroVendedor_NaoEncontrado()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns((ContratoDetalheResult?)null);

        var resultado = await _handler.HandleAsync(Comando(8));

        resultado.Should().BeOfType<AlterarQuantidadeResult.NaoEncontrado>();
    }

    // T1.5.1 (A2, sugestão): ampliar de 5 para 8 no meio do ciclo
    // não gera título; contrato e licença sobem na hora e o
    // próximo título nasce com 8 (provado na integração).
    [Fact]
    public async Task T151_AmpliacaoA2_SemTituloUsoImediato()
    {
        var resultado = await _handler.HandleAsync(
            Comando(8) with { Data = Inicio.AddDays(1) });

        var sucesso = resultado.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.TipoAlteracao.Should().Be("ampliacao");
        sucesso.QuantidadeAntes.Should().Be(5);
        sucesso.QuantidadeDepois.Should().Be(8);
        sucesso.QuantidadePendente.Should().BeNull();
        sucesso.TituloGerado.Should().BeNull();
        sucesso.Efeito.Should().Be("imediata_proximo_titulo");

        await _repo.Received(1).AtualizarQuantidadeContratoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, 8, 80_000, null, Arg.Any<CancellationToken>());
        await _repo.Received(1).AtualizarQuantidadeLicencaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Licenca, "usuario", 8, Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Titulo>(), Arg.Any<CancellationToken>());
        await _repo.Received(1).InserirEventoTrilhaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, "ampliacao", Arg.Any<string>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        await _uow.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    // T1.5.1 (A1): pro-rata dos dias restantes do período
    // corrente. Período 11/12 a 10/01 (31 dias); ampliando em
    // 12/12 restam 30 dias: 3 x R$ 100 x 30/31 = R$ 290,32.
    [Fact]
    public async Task T151_AmpliacaoA1_GeraProRataDiasRestantes()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with { RegraAmpliacao = "pro_rata" });
        Titulo? gravado = null;
        _repo.When(r => r.InserirTituloAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Titulo>(), Arg.Any<CancellationToken>()))
            .Do(call => gravado = call.Arg<Titulo>());

        var resultado = await _handler.HandleAsync(
            Comando(8) with { Data = Inicio.AddDays(1) });

        var sucesso = resultado.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.Efeito.Should().Be("imediata_pro_rata");
        gravado.Should().NotBeNull();
        gravado!.Tipo.Should().Be("pro_rata");
        gravado.Numero.Should().Be(1);
        gravado.ValorCentavos.Should().Be(29_032);
        gravado.QuantidadeFotografada.Should().Be(3);
        gravado.PeriodoInicio.Should().Be(Inicio);
        gravado.PeriodoFim.Should().Be(new DateTime(2027, 1, 10));
        gravado.Vencimento.Should().Be(Inicio.AddDays(1));
    }

    // A1 sem título do período corrente: o título do período
    // ainda vai nascer já com a quantidade nova — pro-rata
    // duplicaria a cobrança.
    [Fact]
    public async Task AmpliacaoA1_SemTituloDoPeriodo_NaoGeraProRata()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with { RegraAmpliacao = "pro_rata" });
        _repo.ListarTitulosDoContratoAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloResult>());

        var resultado = await _handler.HandleAsync(
            Comando(8) with { Data = Inicio.AddDays(1) });

        var sucesso = resultado.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.Efeito.Should().Be("imediata_proximo_titulo");
        sucesso.TituloGerado.Should().BeNull();
        await _repo.DidNotReceive().InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Titulo>(), Arg.Any<CancellationToken>());
    }

    // T1.5.2: redução não recalcula o período nem toca a licença
    // — fica pendente até o próximo título.
    [Fact]
    public async Task T152_Reducao_FicaPendenteSemTocarLicenca()
    {
        var resultado = await _handler.HandleAsync(
            Comando(3) with { Data = Inicio.AddDays(1) });

        var sucesso = resultado.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.TipoAlteracao.Should().Be("reducao");
        sucesso.QuantidadeAntes.Should().Be(5);
        sucesso.QuantidadeDepois.Should().Be(5);
        sucesso.QuantidadePendente.Should().Be(3);
        sucesso.Efeito.Should().Be("pendente_proximo_periodo");
        sucesso.TituloGerado.Should().BeNull();

        await _repo.Received(1).AtualizarQuantidadeContratoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, 5, 50_000, 3, Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().AtualizarQuantidadeLicencaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(),
            Arg.Any<CancellationToken>());
        await _repo.DidNotReceive().InserirTituloAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Titulo>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReducaoPendente_VoltarAVigente_CancelaPendencia()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with { QuantidadePendente = 3 });

        var resultado = await _handler.HandleAsync(Comando(5));

        var sucesso = resultado.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.Efeito.Should().Be("pendente_cancelada");
        sucesso.QuantidadePendente.Should().BeNull();
        await _repo.Received(1).AtualizarQuantidadeContratoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, 5, 50_000, null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AmpliacaoComPendente_CancelaPendencia()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with { QuantidadePendente = 3 });

        var resultado = await _handler.HandleAsync(Comando(8));

        var sucesso = resultado.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.QuantidadeDepois.Should().Be(8);
        sucesso.QuantidadePendente.Should().BeNull();
    }

    // Compra única: delta é compra nova integral; redução é
    // rejeitada (assento comprado é definitivo).
    [Fact]
    public async Task CompraUnica_AmpliacaoGeraParcelaDoDelta_ReducaoRejeitada()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with
            {
                Tipo = "compra_unica",
                Periodicidade = null,
                NumeroParcelas = 3,
                QuantidadeContratada = 2,
            });
        _repo.ListarTitulosDoContratoAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new List<TituloResult>
            {
                TituloPeriodo() with
                {
                    Tipo = "parcela_compra_unica",
                    Numero = 3,
                    PeriodoInicio = null,
                    PeriodoFim = null,
                },
            });
        Titulo? gravado = null;
        _repo.When(r => r.InserirTituloAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Titulo>(), Arg.Any<CancellationToken>()))
            .Do(call => gravado = call.Arg<Titulo>());

        var ampliacao = await _handler.HandleAsync(
            Comando(5) with { Data = Inicio.AddDays(1) });
        var sucesso = ampliacao.Should()
            .BeOfType<AlterarQuantidadeResult.Sucesso>().Subject.Resultado;
        sucesso.Efeito.Should().Be("imediata_compra_unica");
        gravado.Should().NotBeNull();
        gravado!.Tipo.Should().Be("parcela_compra_unica");
        gravado.Numero.Should().Be(4);
        // Delta de 3 x R$ 100, integral, sem pro-rata.
        gravado.ValorCentavos.Should().Be(30_000);
        gravado.QuantidadeFotografada.Should().Be(3);

        var reducao = await _handler.HandleAsync(Comando(1));
        reducao.Should().BeOfType<AlterarQuantidadeResult.Invalido>();
    }

    [Fact]
    public async Task Handle_IgualVigenteSemPendente_E_Cancelado_E_DataFutura_Invalidos()
    {
        (await _handler.HandleAsync(Comando(5)))
            .Should().BeOfType<AlterarQuantidadeResult.Invalido>();

        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with { Status = "cancelado" });
        (await _handler.HandleAsync(Comando(8)))
            .Should().BeOfType<AlterarQuantidadeResult.Invalido>();

        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe());
        (await _handler.HandleAsync(
                Comando(8) with { Data = DateTime.UtcNow.Date.AddDays(1) }))
            .Should().BeOfType<AlterarQuantidadeResult.Invalido>();

        (await _handler.HandleAsync(Comando(0)))
            .Should().BeOfType<AlterarQuantidadeResult.Invalido>();
    }

    // D6 na geração: o próximo título aplica a redução pendente
    // no contrato, na licença e na fotografia do título.
    [Fact]
    public async Task GerarProximo_ComReducaoPendente_AplicaNoTitulo()
    {
        _repo.BuscarPorIdAsync(Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(Detalhe() with { QuantidadePendente = 3 });
        Titulo? gravado = null;
        _repo.When(r => r.InserirTituloAsync(
                Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
                Arg.Any<Titulo>(), Arg.Any<CancellationToken>()))
            .Do(call => gravado = call.Arg<Titulo>());

        var handler = new GerarProximoTituloHandler(_repo, _uow);
        var resultado = await handler.HandleAsync(
            new GerarProximoTituloCommand(
                Vendedor, Guid.NewGuid(), ContratoId, null));

        resultado.Should().BeOfType<GerarProximoTituloResult.Sucesso>();
        gravado.Should().NotBeNull();
        gravado!.Numero.Should().Be(2);
        gravado.QuantidadeFotografada.Should().Be(3);
        gravado.ValorCentavos.Should().Be(30_000);
        await _repo.Received(1).AtualizarQuantidadeContratoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, 3, 30_000, null, Arg.Any<CancellationToken>());
        await _repo.Received(1).AtualizarQuantidadeLicencaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Licenca, "usuario", 3, Arg.Any<CancellationToken>());
        await _repo.Received(1).InserirEventoTrilhaAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            ContratoId, "reducao", Arg.Any<string>(),
            Arg.Any<Guid?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void CalculoProRata_E_PeriodoCorrente()
    {
        CalculoFinanceiro.ValorProRataCentavos(
                deltaQuantidade: 3, precoUnitarioCentavos: 10_000,
                meses: 1, descontoPercentual: 0,
                diasRestantes: 16, diasPeriodo: 31)
            .Should().Be(15_484);
        CalculoFinanceiro.ValorProRataCentavos(
                deltaQuantidade: 3, precoUnitarioCentavos: 10_000,
                meses: 1, descontoPercentual: 10,
                diasRestantes: 31, diasPeriodo: 31)
            .Should().Be(27_000);

        var (inicio, fim) = CalculoFinanceiro.PeriodoCorrente(
            Inicio, meses: 3, new DateTime(2027, 2, 1));
        inicio.Should().Be(Inicio);
        fim.Should().Be(new DateTime(2027, 3, 10));

        var (inicio2, fim2) = CalculoFinanceiro.PeriodoCorrente(
            Inicio, meses: 1, new DateTime(2027, 1, 11));
        inicio2.Should().Be(new DateTime(2027, 1, 11));
        fim2.Should().Be(new DateTime(2027, 2, 10));
    }


    // T2.4 (efeito por instalação): ampliação recusada do
    // estágio 2 em diante — título vencido em 11/12, alteração
    // em 13/12 (2 dias de atraso, tolerância). Nada grava.
    [Fact]
    public async Task Handle_AmpliacaoEmTolerancia_Recusada()
    {
        _repo.ObterDadosReguaAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new DadosReguaContratoResult(
                "ativo", 5, 6, 15, 15, 90, "automatico", false,
                [new TituloAbertoRegua(
                    Guid.NewGuid(), 1, Inicio, 50_000, "aberto")]));

        var resultado = await _handler.HandleAsync(
            Comando(8) with { Data = Inicio.AddDays(2) });

        var invalido = resultado.Should()
            .BeOfType<AlterarQuantidadeResult.Invalido>().Subject;
        invalido.Erros.Should().ContainSingle()
            .Which.Should().Contain("estágio 2");
        await _repo.DidNotReceive().AtualizarQuantidadeContratoAsync(
            Arg.Any<IDbConnection>(), Arg.Any<IDbTransaction>(),
            Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<long>(),
            Arg.Any<int?>(), Arg.Any<CancellationToken>());
    }

    // T2.4: redução continua permitida devendo — a recusa é
    // só para crescer (ampliação/instalação nova).
    [Fact]
    public async Task Handle_ReducaoEmTolerancia_Permitida()
    {
        _repo.ObterDadosReguaAsync(
                Vendedor, ContratoId, Arg.Any<CancellationToken>())
            .Returns(new DadosReguaContratoResult(
                "ativo", 5, 6, 15, 15, 90, "automatico", false,
                [new TituloAbertoRegua(
                    Guid.NewGuid(), 1, Inicio, 50_000, "aberto")]));

        var resultado = await _handler.HandleAsync(
            Comando(3) with { Data = Inicio.AddDays(2) });

        resultado.Should().BeOfType<AlterarQuantidadeResult.Sucesso>()
            .Which.Resultado.QuantidadePendente.Should().Be(3);
    }

    private static AlterarQuantidadeCommand Comando(int quantidadeNova) => new(
        IdCliente: Vendedor,
        IdUsuario: Guid.NewGuid(),
        ContratoId: ContratoId,
        QuantidadeNova: quantidadeNova,
        Data: null,
        Motivo: "equipe cresceu",
        VencimentoTitulo: null);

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
        QuantidadeContratada: 5,
        PrecoUnitarioCentavos: 10_000,
        DescontoPercentual: 0,
        ValorPeriodoCentavos: 50_000,
        EquivalenteMensalCentavos: 50_000,
        DataInicio: Inicio,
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

    private static TituloResult TituloPeriodo() => new(
        Id: Guid.NewGuid(),
        ContratoId: ContratoId,
        ClienteNome: "Empresa Cliente LTDA",
        AplicativoTitulo: "ERP Teste",
        Numero: 1,
        Tipo: "periodo",
        ValorCentavos: 50_000,
        SaldoCentavos: 50_000,
        Vencimento: Inicio,
        PeriodoInicio: Inicio,
        PeriodoFim: new DateTime(2027, 1, 10),
        Status: "aberto",
        SituacaoExibida: "a_vencer",
        QuantidadeFotografada: 5,
        PrecoUnitarioCentavos: 10_000,
        MesesFotografados: 1,
        DescontoPercentual: 0,
        CriadoEm: DateTime.UtcNow);
}
