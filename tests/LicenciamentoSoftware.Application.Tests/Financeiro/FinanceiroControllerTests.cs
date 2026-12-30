using FluentAssertions;
using LicenciamentoSoftware.Api.Controllers;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Endpoints do módulo financeiro: sempre disponível, sem
/// controle de flag — 404 só para registro inexistente ou de
/// outro vendedor, sem vazar dado — e os papéis seguem a
/// decisão D7 (Leitor consulta, OperadorCliente cadastra).
/// </summary>
public class FinanceiroControllerTests
{
    private readonly IContratoRepository _repo = Substitute.For<IContratoRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IGeradorFaturaPdf _geradorPdf =
        Substitute.For<IGeradorFaturaPdf>();
    private readonly IEmailService _email =
        Substitute.For<IEmailService>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly ICredencialProvedorRepository _credenciais =
        Substitute.For<ICredencialProvedorRepository>();
    private readonly IProtetorCredencialProvedor _protetor =
        Substitute.For<IProtetorCredencialProvedor>();
    private readonly IProvedorPix _provedor =
        Substitute.For<IProvedorPix>();
    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();
    private readonly FinanceiroController _controller;

    private static readonly Guid Vendedor = Guid.NewGuid();
    private static readonly Guid Licenca = Guid.NewGuid();

    public FinanceiroControllerTests()
    {
        _currentUser.IdCliente.Returns(Vendedor);
        _currentUser.Id.Returns(Guid.NewGuid());
        _controller = new FinanceiroController(
            new ObterStatusFinanceiroHandler(_repo),
            new ListarLicencasDisponiveisHandler(_repo),
            new ListarContratosHandler(_repo),
            new CriarContratoHandler(_repo, _uow),
            new BuscarContratoPorIdHandler(_repo),
            new ListarTrilhaContratoHandler(_repo),
            new GerarProximoTituloHandler(_repo, _uow),
            new ListarTitulosHandler(_repo),
            new ListarTitulosContratoHandler(_repo),
            new RegistrarBaixaHandler(_repo, _uow),
            new EstornarBaixaHandler(_repo, _uow),
            new ListarBaixasTituloHandler(_repo),
            new AlterarQuantidadeHandler(_repo, _uow),
            new ObterResumoFinanceiroHandler(_repo),
            new ObterReceitaPrevistaHandler(_repo),
            new ObterCarteiraVencidaHandler(_repo),
            new ObterTaxaRecuperacaoHandler(_repo),
            new ObterReguaContratoHandler(_repo),
            new ListarInadimplenciaHandler(_repo),
            new ListarSugestoesCancelamentoHandler(_repo),
            new ListarElegiveisMigracaoHandler(_repo),
            new AplicarMigracaoPeriodicidadeHandler(_repo, _uow),
            new CancelarMigracaoPendenteHandler(_repo, _uow),
            new ConfirmarEstagioHandler(_repo, _uow),
            new ReverterConfirmacaoHandler(_repo, _uow),
            new RenegociarTituloHandler(_repo, _uow),
            new AtualizarAvisosClienteFinalHandler(_repo, _uow),
            new ListarFaturasHandler(_repo),
            new BuscarFaturaHandler(_repo),
            new EmitirFaturaTituloHandler(_repo, _uow),
            new BaixarFaturaPdfHandler(
                _repo, _uow, _geradorPdf, _clock),
            new ReenviarFaturaEmailHandler(
                _repo, _uow, _geradorPdf, _email, _clock),
            new RegistrarReferenciaFiscalFaturaHandler(
                _repo, _uow),
            new ObterProvedorPixHandler(_credenciais),
            new SalvarCredencialProvedorHandler(
                _credenciais, _protetor, _provedor,
                _uow),
            new RemoverCredencialProvedorHandler(
                _credenciais, _uow),
            new TestarCredencialProvedorHandler(
                _credenciais, _protetor, _provedor,
                _uow),
            new TrocarAmbienteProvedorHandler(
                _credenciais, _uow),
            new ConferenciaProvedorService(
                _repo, _credenciais,
                Substitute.For<ICobrancaPixRepository>(),
                Substitute.For<IEventoProvedorRepository>(),
                _protetor, _provedor,
                Substitute.For<IConciliacaoPixService>(),
                () => _uow,
                NullLogger<ConferenciaProvedorService>
                    .Instance),
            new ListarConciliacaoHandler(
                Substitute.For<IFilaConciliacaoRepository>()),
            new ResolverConciliacaoHandler(
                _repo,
                Substitute.For<IFilaConciliacaoRepository>(),
                Substitute.For<IConciliacaoPixRepository>(),
                _uow),
            _currentUser);
    }

    [Fact]
    // Sem controle de flag: o cadastro chega ao handler e
    // 404 aqui é só licença inexistente/de outro vendedor.
    public async Task CriarContrato_SemControleDeFlag_LicencaInexistente404()
    {
        var resultado = await _controller.CriarContrato(Requisicao(), default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).BuscarLicencaDoVendedorAsync(
            Vendedor, Licenca, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListarContratos_SemControleDeFlag_ListaNormalmente()
    {
        _repo.ListarAsync(
                Vendedor, null, null, null, 1, 20,
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<ContratoResult>([], 0, 1, 20));

        var resultado = await _controller.ListarContratos(
            null, null, null, 1, 20, default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<PagedResult<ContratoResult>>()
            .Which.Total.Should().Be(0);
    }

    [Fact]
    // Status só devolve as sugestões da régua: sem campo de
    // módulo ativo, para qualquer conta.
    public async Task Status_SemControleDeFlag_DevolveSugestoes()
    {
        _repo.ListarReguaGlobalAsync(Arg.Any<CancellationToken>())
            .Returns([new ReguaSugestaoResult(
                "mensal", 5, 6, 15, 15)]);

        var resultado = await _controller.Status(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        var status = ok.Value.Should().BeOfType<StatusFinanceiroResult>().Subject;
        status.SugestoesRegua.Should().ContainSingle()
            .Which.Periodicidade.Should().Be("mensal");
    }

    [Fact]
    public async Task GerarProximoTitulo_SemControleDeFlag_ContratoInexistente404()
    {
        var contratoId = Guid.NewGuid();

        var resultado = await _controller.GerarProximoTitulo(
            contratoId, new GerarProximoTituloRequest(), default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).BuscarPorIdAsync(
            Vendedor, contratoId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListarTitulos_SemControleDeFlag_ListaNormalmente()
    {
        _repo.ListarTitulosAsync(
                Vendedor, null, null, null, 1, 20,
                Arg.Any<DateTime?>(), Arg.Any<DateTime?>(),
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<TituloResult>([], 0, 1, 20));

        var resultado = await _controller.ListarTitulos(
            null, null, null, null, null, 1, 20, default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<PagedResult<TituloResult>>()
            .Which.Total.Should().Be(0);
    }

    [Fact]
    public async Task RegistrarBaixa_SemControleDeFlag_TituloInexistente404()
    {
        var tituloId = Guid.NewGuid();

        var resultado = await _controller.RegistrarBaixa(
            tituloId,
            new RegistrarBaixaRequest(
                DateTime.UtcNow.Date, 20_000, "pix_manual"),
            default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).BuscarTituloDoVendedorAsync(
            Vendedor, tituloId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EstornarBaixa_SemControleDeFlag_BaixaInexistente404()
    {
        var baixaId = Guid.NewGuid();

        var resultado = await _controller.EstornarBaixa(
            baixaId, new EstornarBaixaRequest("motivo"), default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).BuscarBaixaDoVendedorAsync(
            Vendedor, baixaId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resumo_SemControleDeFlag_DevolvePrevisaoDoVendedor()
    {
        var esperado = new ResumoFinanceiroResult(
            new DateTime(2026, 12, 12),
            new FaixaResumoResult(10_000, 1, null, null),
            new FaixaResumoResult(20_000, 2,
                new DateTime(2026, 12, 12), new DateTime(2027, 1, 11)),
            new FaixaResumoResult(30_000, 3,
                new DateTime(2027, 1, 1), new DateTime(2027, 1, 31)));
        _repo.ObterResumoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(esperado);

        var resultado = await _controller.Resumo(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(esperado);
        await _repo.Received(1).ObterResumoAsync(
            Vendedor, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Resumo_DevolvePrevisaoDoVendedor()
    {
        var esperado = new ResumoFinanceiroResult(
            new DateTime(2026, 12, 12),
            new FaixaResumoResult(10_000, 1, null, null),
            new FaixaResumoResult(20_000, 2,
                new DateTime(2026, 12, 12), new DateTime(2027, 1, 11)),
            new FaixaResumoResult(30_000, 3,
                new DateTime(2027, 1, 1), new DateTime(2027, 1, 31)));
        _repo.ObterResumoAsync(Vendedor, Arg.Any<CancellationToken>())
            .Returns(esperado);

        var resultado = await _controller.Resumo(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeSameAs(esperado);
    }

    // Fase 5, tarefa 5.1 (H1): receita prevista é
    // consulta do Leitor, sempre disponível — sem
    // controle de flag, lê os dados do painel.
    [Fact]
    public async Task ReceitaPrevista_SemControleDeFlag_DevolvePainelDoVendedor()
    {
        _repo.ObterDadosReceitaPrevistaAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<DateTime>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(new DadosReceitaPrevistaResult(
                [], [], 0));

        var resultado = await _controller.ReceitaPrevista(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<ReceitaPrevistaResult>()
            .Which.Meses.Should().HaveCount(12);
        await _repo.Received(1).ObterDadosReceitaPrevistaAsync(
            Vendedor, Arg.Any<DateTime>(),
            Arg.Any<DateTime>(), Arg.Any<DateTime>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReceitaPrevista_DevolvePainelDoVendedor()
    {
        _repo.ObterDadosReceitaPrevistaAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<DateTime>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(new DadosReceitaPrevistaResult(
                [], [], 0));

        var resultado = await _controller.ReceitaPrevista(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        var painel = ok.Value.Should()
            .BeOfType<ReceitaPrevistaResult>().Subject;
        painel.Meses.Should().HaveCount(12);
        painel.Meses.Sum(m => m.PrevistoCentavos).Should().Be(0);
        painel.Meses.Sum(m => m.FaturadoCentavos).Should().Be(0);
    }

    [Fact]
    public void ReceitaPrevista_ExigeLeitor()
    {
        var metodo = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.ReceitaPrevista));
        metodo.Should().NotBeNull();
        var atributo = metodo!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false)
            .Cast<AuthorizeAttribute>()
            .Should().ContainSingle().Subject;
        atributo.Policy.Should().Be("Leitor");
    }

    // Fase 5, tarefa 5.2 (H4): carteira vencida é
    // consulta do Leitor, sempre disponível — sem
    // controle de flag, lê os títulos vencidos.
    [Fact]
    public async Task CarteiraVencida_SemControleDeFlag_DevolveCarteiraDoVendedor()
    {
        _repo.ObterDadosCarteiraVencidaAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(new DadosCarteiraVencidaResult([]));

        var resultado = await _controller.CarteiraVencida(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<CarteiraVencidaResult>()
            .Which.TotalSaldoCentavos.Should().Be(0);
        await _repo.Received(1).ObterDadosCarteiraVencidaAsync(
            Vendedor, Arg.Any<DateTime>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CarteiraVencida_DevolveCarteiraDoVendedor()
    {
        _repo.ObterDadosCarteiraVencidaAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(new DadosCarteiraVencidaResult([]));

        var resultado = await _controller.CarteiraVencida(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        var carteira = ok.Value.Should()
            .BeOfType<CarteiraVencidaResult>().Subject;
        carteira.TotalSaldoCentavos.Should().Be(0);
        carteira.Faixas.Should().HaveCount(4);
        carteira.Faixas.Sum(f => f.TotalSaldoCentavos)
            .Should().Be(carteira.TotalSaldoCentavos);
        carteira.Estagios.Sum(e => e.TotalSaldoCentavos)
            .Should().Be(carteira.TotalSaldoCentavos);
    }

    [Fact]
    public void CarteiraVencida_ExigeLeitor()
    {
        var metodo = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.CarteiraVencida));
        metodo.Should().NotBeNull();
        var atributo = metodo!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false)
            .Cast<AuthorizeAttribute>()
            .Should().ContainSingle().Subject;
        atributo.Policy.Should().Be("Leitor");
    }

    // Fase 5, tarefa 5.3 (H3/H6): taxa de recuperação
    // e renovações é consulta do Leitor, sempre
    // disponível — sem controle de flag, lê a coorte.
    [Fact]
    public async Task TaxaRecuperacao_SemControleDeFlag_DevolvePainelDoVendedor()
    {
        _repo.ObterDadosTaxaRecuperacaoAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<DateTime>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(new DadosTaxaRecuperacaoResult([], []));

        var resultado = await _controller.TaxaRecuperacao(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<TaxaRecuperacaoResult>()
            .Which.Meses.Should().HaveCount(6);
        await _repo.Received(1).ObterDadosTaxaRecuperacaoAsync(
            Vendedor, Arg.Any<DateTime>(),
            Arg.Any<DateTime>(), Arg.Any<DateTime>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TaxaRecuperacao_DevolvePainelDoVendedor()
    {
        _repo.ObterDadosTaxaRecuperacaoAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<DateTime>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns(new DadosTaxaRecuperacaoResult([], []));

        var resultado = await _controller.TaxaRecuperacao(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        var painel = ok.Value.Should()
            .BeOfType<TaxaRecuperacaoResult>().Subject;
        painel.Meses.Should().HaveCount(6);
        painel.Meses.Should().OnlyContain(
            m => m.TaxaValorPercentual == null
                 && m.TaxaQuantidadePercentual == null);
        painel.Renovacoes.Should().BeEmpty();
        painel.QuantidadeRenovacoes.Should().Be(0);
        painel.ValorRenovacoesCentavos.Should().Be(0);
    }

    [Fact]
    public void TaxaRecuperacao_ExigeLeitor()
    {
        var metodo = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.TaxaRecuperacao));
        metodo.Should().NotBeNull();
        var atributo = metodo!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false)
            .Cast<AuthorizeAttribute>()
            .Should().ContainSingle().Subject;
        atributo.Policy.Should().Be("Leitor");
    }

    // Fase 5, tarefa 5.5 (H5): sugestões de
    // cancelamento é consulta do Leitor, sempre
    // disponível — sem controle de flag, devolve a lista
    // do vendedor (vazia sem contrato além do prazo).
    // Cancelar continua no endpoint de confirmação, só
    // do AdministradorCliente.
    [Fact]
    public async Task SugestoesCancelamento_SemControleDeFlag_DevolveListaDoVendedor()
    {
        _repo.ListarDadosReguaContratosAsync(
                Vendedor, Arg.Any<CancellationToken>())
            .Returns([]);

        var resultado = await _controller.SugestoesCancelamento(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should()
            .BeAssignableTo<IReadOnlyList<SugestaoCancelamentoResult>>()
            .Which.Should().BeEmpty();
        await _repo.Received(1).ListarDadosReguaContratosAsync(
            Vendedor, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SugestoesCancelamento_DevolveListaDoVendedor()
    {
        _repo.ListarDadosReguaContratosAsync(
                Vendedor, Arg.Any<CancellationToken>())
            .Returns([]);

        var resultado = await _controller.SugestoesCancelamento(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should()
            .BeAssignableTo<IReadOnlyList<SugestaoCancelamentoResult>>()
            .Which.Should().BeEmpty();
    }

    [Fact]
    public void SugestoesCancelamento_ExigeLeitor()
    {
        var metodo = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.SugestoesCancelamento));
        metodo.Should().NotBeNull();
        var atributo = metodo!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false)
            .Cast<AuthorizeAttribute>()
            .Should().ContainSingle().Subject;
        atributo.Policy.Should().Be("Leitor");
    }

    // Fase 5, tarefa 5.6 (H7): elegíveis à migração é
    // consulta do Leitor, sempre disponível — sem
    // controle de flag, devolve a lista do vendedor.
    // Registrar a troca é do OperadorCliente, como
    // alterar quantidade.
    [Fact]
    public async Task ElegiveisMigracao_SemControleDeFlag_DevolveListaDoVendedor()
    {
        _repo.ListarDadosMigracaoPeriodicidadeAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns([]);

        var resultado = await _controller.ElegiveisMigracao(
            incluirInelegiveis: true, default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should()
            .BeAssignableTo<
                IReadOnlyList<ContratoElegivelMigracaoResult>>()
            .Which.Should().BeEmpty();
        await _repo.Received(1)
            .ListarDadosMigracaoPeriodicidadeAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ElegiveisMigracao_DevolveListaDoVendedor()
    {
        _repo.ListarDadosMigracaoPeriodicidadeAsync(
                Vendedor, Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>())
            .Returns([]);

        var resultado = await _controller.ElegiveisMigracao(
            incluirInelegiveis: false, default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should()
            .BeAssignableTo<
                IReadOnlyList<ContratoElegivelMigracaoResult>>()
            .Which.Should().BeEmpty();
    }

    [Fact]
    public void ElegiveisMigracao_ExigeLeitor()
    {
        var metodo = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.ElegiveisMigracao));
        metodo.Should().NotBeNull();
        var atributo = metodo!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false)
            .Cast<AuthorizeAttribute>()
            .Should().ContainSingle().Subject;
        atributo.Policy.Should().Be("Leitor");
    }

    [Fact]
    public async Task AplicarMigracao_SemControleDeFlag_ContratoInexistente404()
    {
        var contratoId = Guid.NewGuid();

        var resultado = await _controller.AplicarMigracao(
            contratoId,
            new AplicarMigracaoPeriodicidadeRequest(
                "anual", 9_000, 0m),
            default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).BuscarPorIdAsync(
            Vendedor, contratoId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void AplicarMigracao_ExigeOperadorCliente()
    {
        var metodo = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.AplicarMigracao));
        metodo.Should().NotBeNull();
        var atributo = metodo!
            .GetCustomAttributes(typeof(AuthorizeAttribute), false)
            .Cast<AuthorizeAttribute>()
            .Should().ContainSingle().Subject;
        atributo.Policy.Should().Be("OperadorCliente");
    }

    [Fact]
    public async Task CancelarMigracaoPendente_SemControleDeFlag_ContratoInexistente404()
    {
        var contratoId = Guid.NewGuid();

        var resultado = await _controller
            .CancelarMigracaoPendente(contratoId, default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).BuscarPorIdAsync(
            Vendedor, contratoId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReguaContrato_SemControleDeFlag_ContratoInexistente404()
    {
        var contratoId = Guid.NewGuid();

        var resultado = await _controller.ReguaContrato(
            contratoId, default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).ObterDadosReguaAsync(
            Vendedor, contratoId,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Inadimplencia_SemControleDeFlag_ListaNormalmente()
    {
        _repo.ListarDadosReguaContratosAsync(
                Vendedor, Arg.Any<CancellationToken>())
            .Returns([]);
        _repo.ListarUltimosAvisosAsync(
                Vendedor, Arg.Any<IReadOnlyList<Guid>>(),
                Arg.Any<CancellationToken>())
            .Returns([]);

        var resultado = await _controller.Inadimplencia(default);

        var ok = resultado.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should()
            .BeAssignableTo<IReadOnlyList<InadimplenciaItemResult>>()
            .Which.Should().BeEmpty();
        await _repo.Received(1).ListarDadosReguaContratosAsync(
            Vendedor, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConfirmarEstagio_SemControleDeFlag_ContratoInexistente404()
    {
        var contratoId = Guid.NewGuid();

        var resultado = await _controller.ConfirmarEstagio(
            contratoId, new ConfirmarEstagioRequest(4, "motivo"),
            default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).ObterDadosReguaAsync(
            Vendedor, contratoId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConfirmarCancelamento_SemPapelAdministrador_Forbid()
    {
        // Cancelamento (5) é só do AdministradorCliente, mesmo o
        // endpoint aceitando Operador para restrito/suspenso.
        var resultado = await _controller.ConfirmarEstagio(
            Guid.NewGuid(), new ConfirmarEstagioRequest(5, "motivo"),
            default);

        resultado.Should().BeOfType<ForbidResult>();
    }

    [Fact]
    public async Task ReverterConfirmacao_SemControleDeFlag_ContratoInexistente404()
    {
        var contratoId = Guid.NewGuid();

        var resultado = await _controller.ReverterConfirmacao(
            contratoId, new ReverterConfirmacaoRequest("motivo"),
            default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).ObterDadosReguaAsync(
            Vendedor, contratoId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RenegociarTitulo_SemControleDeFlag_TituloInexistente404()
    {
        var tituloId = Guid.NewGuid();

        var resultado = await _controller.RenegociarTitulo(
            tituloId,
            new RenegociarTituloRequest(
                "reagendar", DateTime.UtcNow.Date.AddDays(15)),
            default);

        resultado.Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).BuscarTituloDoVendedorAsync(
            Vendedor, tituloId,
            Arg.Any<CancellationToken>());
    }


    [Fact]
    // Sem controle de flag: listar faturas responde
    // normalmente e 404 nos demais é só fatura/título
    // inexistente ou de outro vendedor.
    public async Task Faturas_SemControleDeFlag_ListaNormalmenteE404SoSeInexistente()
    {
        _repo.ListarFaturasAsync(
                Vendedor, null, null, null, 1, 20,
                Arg.Any<CancellationToken>())
            .Returns(new PagedResult<FaturaResult>([], 0, 1, 20));

        var lista = await _controller.ListarFaturas(
            null, null, null, 1, 20, default);
        var ok = lista.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeOfType<PagedResult<FaturaResult>>()
            .Which.Total.Should().Be(0);
        (await _controller.BuscarFatura(Guid.NewGuid(), default))
            .Should().BeOfType<NotFoundResult>();
        (await _controller.EmitirFaturaTitulo(
            Guid.NewGuid(), default))
            .Should().BeOfType<NotFoundResult>();
        // 3.5/F4: baixar o PDF e reenviar também chegam
        // ao handler — nenhum endpoint público.
        (await _controller.BaixarFaturaPdf(
            Guid.NewGuid(), default))
            .Should().BeOfType<NotFoundResult>();
        (await _controller.ReenviarFatura(
            Guid.NewGuid(), default))
            .Should().BeOfType<NotFoundResult>();
        // 3.6: registrar a referência fiscal idem.
        (await _controller.RegistrarReferenciaFiscal(
            Guid.NewGuid(),
            new RegistrarReferenciaFiscalRequest(
                "NFS-e", "000123"),
            default))
            .Should().BeOfType<NotFoundResult>();
        await _repo.Received(1).ListarFaturasAsync(
            Vendedor, null, null, null, 1, 20,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Papeis_ClasseLeitorECadastroOperador()
    {
        var classe = typeof(FinanceiroController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        classe.Policy.Should().Be("Leitor");

        var criar = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.CriarContrato))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        criar.Policy.Should().Be("OperadorCliente");

        // D7: gerar título é OperadorCliente; listar é Leitor.
        var gerar = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.GerarProximoTitulo))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        gerar.Policy.Should().Be("OperadorCliente");

        var listar = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.ListarTitulos))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        listar.Policy.Should().Be("Leitor");

        // D5/D7: baixa é OperadorCliente; estorno, só Administrador.
        var baixar = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.RegistrarBaixa))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        baixar.Policy.Should().Be("OperadorCliente");

        var estornar = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.EstornarBaixa))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        estornar.Policy.Should().Be("AdministradorCliente");

        // D7: resumo é consulta, Leitor.
        var resumo = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.Resumo))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        resumo.Policy.Should().Be("Leitor");

        // D7: régua do contrato é consulta, Leitor.
        var regua = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.ReguaContrato))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        regua.Policy.Should().Be("Leitor");

        // 2.6: inadimplência é Leitor; confirmar é Operador
        // (cancelamento exige Administrador no corpo da ação);
        // reverter é só Administrador.
        var inadimplencia = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.Inadimplencia))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        inadimplencia.Policy.Should().Be("Leitor");

        var confirmar = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.ConfirmarEstagio))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        confirmar.Policy.Should().Be("OperadorCliente");

        var reverter = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.ReverterConfirmacao))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        reverter.Policy.Should().Be("AdministradorCliente");

        // D6/D7: alterar quantidade é OperadorCliente.
        var quantidade = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.AlterarQuantidade))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        quantidade.Policy.Should().Be("OperadorCliente");

        // 2.7/E4: renegociar é OperadorCliente; Leitor só lê a
        // cadeia original -> acordo nas consultas.
        var renegociar = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.RenegociarTitulo))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        renegociar.Policy.Should().Be("OperadorCliente");

        // 3.3/F3: corrigir e-mail/opt-out do cliente final
        // é OperadorCliente; Leitor só vê o último aviso na
        // lista de inadimplência.
        var avisos = typeof(FinanceiroController)
            .GetMethod(
                nameof(FinanceiroController.AtualizarAvisosClienteFinal))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        avisos.Policy.Should().Be("OperadorCliente");

        // 3.4/F5: listar/detalhar fatura é Leitor; emitir a
        // de título antigo sob demanda é OperadorCliente.
        var faturas = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.ListarFaturas))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        faturas.Policy.Should().Be("Leitor");

        var emitirFatura = typeof(FinanceiroController)
            .GetMethod(
                nameof(FinanceiroController.EmitirFaturaTitulo))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        emitirFatura.Policy.Should().Be("OperadorCliente");

        // 3.5/F4/D7: baixar o PDF é consulta (Leitor);
        // reenviar por e-mail é ação do OperadorCliente.
        // Nenhuma ação do controller é pública: sem
        // AllowAnonymous em método algum (sem link).
        var baixarPdf = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.BaixarFaturaPdf))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        baixarPdf.Policy.Should().Be("Leitor");

        var reenviar = typeof(FinanceiroController)
            .GetMethod(nameof(FinanceiroController.ReenviarFatura))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        reenviar.Policy.Should().Be("OperadorCliente");

        // 3.6/D7: registrar a referência fiscal é ação
        // do OperadorCliente; Leitor só vê na lista/PDF.
        var referenciaFiscal = typeof(FinanceiroController)
            .GetMethod(
                nameof(FinanceiroController
                    .RegistrarReferenciaFiscal))!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        referenciaFiscal.Policy.Should()
            .Be("OperadorCliente");

        // 4.2/G3: provedor Pix é só do
        // AdministradorCliente — Operador e Leitor nem
        // veem o estado da credencial.
        foreach (var metodo in new[]
        {
            nameof(FinanceiroController.ProvedorPix),
            nameof(FinanceiroController
                .SalvarCredencialProvedor),
            nameof(FinanceiroController
                .RemoverCredencialProvedor),
            nameof(FinanceiroController
                .TestarCredencialProvedor),
            nameof(FinanceiroController
                .TrocarAmbienteProvedor),
        })
        {
            typeof(FinanceiroController)
                .GetMethod(metodo)!
                .GetCustomAttributes(
                    typeof(AuthorizeAttribute), inherit: false)
                .Cast<AuthorizeAttribute>().Single()
                .Policy.Should().Be("AdministradorCliente");
        }

        typeof(FinanceiroController)
            .GetMethods()
            .SelectMany(m => m.GetCustomAttributes(
                typeof(AllowAnonymousAttribute), inherit: false))
            .Should().BeEmpty();
        typeof(FinanceiroController)
            .GetCustomAttributes(
                typeof(AllowAnonymousAttribute), inherit: false)
            .Should().BeEmpty();
    }

    // 4.2/G3: sem controle de flag, o provedor Pix
    // responde normalmente; ambiente fora de
    // teste/producao é 422.
    [Fact]
    public async Task ProvedorPix_SemControleDeFlag_RespondeNormalmente()
    {
        _provedor.TestarConexaoAsync(
                Arg.Any<CredencialProvedor>(),
                Arg.Any<CancellationToken>())
            .Returns(ResultadoProvedor.Ok(true));
        _protetor.Proteger(Arg.Any<string>())
            .Returns("protegido");
        _credenciais.Provedor.Returns("mercado_pago");
        _credenciais.ObterStatusAsync(
                Vendedor, Arg.Any<CancellationToken>())
            .Returns(new ProvedorPixStatusResult(
                "mercado_pago", "teste",
                [
                    new CredencialAmbienteResult(
                        "teste", true,
                        new DateTime(2025, 1, 1), null,
                        new DateTime(2025, 1, 1)),
                    new CredencialAmbienteResult(
                        "producao", true,
                        new DateTime(2025, 1, 1), null,
                        new DateTime(2025, 1, 1)),
                ],
                null));
        _controller.ControllerContext =
            new ControllerContext
            {
                HttpContext =
                    new Microsoft.AspNetCore.Http
                        .DefaultHttpContext(),
            };

        (await _controller.ProvedorPix(default))
            .Should().BeOfType<OkObjectResult>();
        (await _controller.SalvarCredencialProvedor(
                "teste",
                new SalvarCredencialProvedorRequest(
                    "token-falso", "segredo-falso"),
                default))
            .Should().BeOfType<OkObjectResult>();
        (await _controller.TrocarAmbienteProvedor(
                new TrocarAmbienteProvedorRequest("producao"),
                default))
            .Should().BeOfType<OkObjectResult>();
    }

    // 4.6/G4: "consultar agora" é do OperadorCliente
    // (quem dá baixa, D7) e, sem controle de flag, 404
    // é só fatura inexistente/de outro vendedor.
    [Fact]
    public async Task ConsultarPixFatura_SemControleDeFlag_404SoSeInexistente()
    {
        (await _controller.ConsultarPixFatura(
                Guid.NewGuid(), default))
            .Should().BeOfType<NotFoundResult>();

        var metodo = typeof(FinanceiroController)
            .GetMethod(
                nameof(FinanceiroController
                    .ConsultarPixFatura))!;
        var policy = metodo
            .GetCustomAttributes(
                typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single();
        policy.Policy.Should().Be("OperadorCliente");
    }

    [Fact]
    public async Task ProvedorPix_AmbienteInvalido_422()
    {
        (await _controller.SalvarCredencialProvedor(
                "homologacao",
                new SalvarCredencialProvedorRequest(
                    "token-falso", "segredo-falso"),
                default))
            .Should().BeOfType<UnprocessableEntityObjectResult>();
        (await _controller.TrocarAmbienteProvedor(
                new TrocarAmbienteProvedorRequest("homologacao"),
                default))
            .Should().BeOfType<UnprocessableEntityObjectResult>();
    }

    // 4.2/G3 (critério da issue #297): salvar devolve
    // só estado + resultado do teste — nem token nem
    // segredo aparecem na resposta serializada.
    [Fact]
    public async Task SalvarCredencial_RespostaSemValor()
    {
        _provedor.TestarConexaoAsync(
                Arg.Any<CredencialProvedor>(),
                Arg.Any<CancellationToken>())
            .Returns(ResultadoProvedor.Ok(true));
        _protetor.Proteger(Arg.Any<string>())
            .Returns("protegido");
        _credenciais.Provedor.Returns("mercado_pago");
        _credenciais.ObterStatusAsync(
                Vendedor, Arg.Any<CancellationToken>())
            .Returns(new ProvedorPixStatusResult(
                "mercado_pago", null,
                [
                    new CredencialAmbienteResult(
                        "teste", true,
                        new DateTime(2025, 1, 1), null,
                        new DateTime(2025, 1, 1)),
                    new CredencialAmbienteResult(
                        "producao", false, null, null, null),
                ],
                null));
        _controller.ControllerContext =
            new ControllerContext
            {
                HttpContext =
                    new Microsoft.AspNetCore.Http
                        .DefaultHttpContext(),
            };

        var resultado = await _controller
            .SalvarCredencialProvedor(
                "teste",
                new SalvarCredencialProvedorRequest(
                    "token-falso-secreto",
                    "segredo-falso-secreto"),
                default);

        var ok = resultado.Should()
            .BeOfType<OkObjectResult>().Subject;
        var json = System.Text.Json.JsonSerializer
            .Serialize(ok.Value);
        json.Should().NotContain("token-falso-secreto");
        json.Should().NotContain("segredo-falso-secreto");
        json.Should().NotContain("protegido");
    }

    // 4.7/G5/G6: Leitor lista a fila, OperadorCliente
    // resolve; sem controle de flag, listar responde
    // normalmente e resolver item inexistente é 404.
    [Fact]
    public async Task Conciliacao_SemControleDeFlag_ListaNormalmenteEPapeis()
    {
        (await _controller.ListarConciliacao(
                "pendente", default))
            .Should().BeOfType<OkObjectResult>();
        (await _controller.ResolverConciliacao(
                Guid.NewGuid(),
                new ResolverConciliacaoRequest(
                    "devolver", null, "devolvi no banco"),
                default))
            .Should().BeOfType<NotFoundResult>();

        var listar = typeof(FinanceiroController)
            .GetMethod(
                nameof(FinanceiroController
                    .ListarConciliacao))!;
        listar.GetCustomAttributes(
                typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single()
            .Policy.Should().Be("Leitor");
        var resolver = typeof(FinanceiroController)
            .GetMethod(
                nameof(FinanceiroController
                    .ResolverConciliacao))!;
        resolver.GetCustomAttributes(
                typeof(AuthorizeAttribute), inherit: false)
            .Cast<AuthorizeAttribute>().Single()
            .Policy.Should().Be("OperadorCliente");
    }

    // 4.7/D7: cancelar a baixa é estorno — sem papel
    // de AdministradorCliente, nem chega ao handler.
    [Fact]
    public async Task ResolverConciliacao_CancelarBaixaSemAdmin_Forbid()
    {

        (await _controller.ResolverConciliacao(
                Guid.NewGuid(),
                new ResolverConciliacaoRequest(
                    "cancelar_baixa", null, "baixa errada"),
                default))
            .Should().BeOfType<ForbidResult>();
    }

    private static CriarContratoRequest Requisicao() => new(
        LicencaId: Licenca,
        Tipo: "assinatura",
        Periodicidade: "mensal",
        DataInicio: new DateTime(2026, 12, 11),
        DiaVencimento: 11,
        PeriodoTesteDias: 7,
        TipoContagem: "usuario",
        QuantidadeContratada: 5,
        PrecoUnitarioCentavos: 5_000);
}
