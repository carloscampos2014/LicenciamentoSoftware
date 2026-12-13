using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Handlers;
using LicenciamentoSoftware.Application.Licenca.Results;
using LicenciamentoSoftware.Domain.ValueObjects;
using NSubstitute;

namespace LicenciamentoSoftware.Application.Tests.Licenca;

/// <summary>
/// Validação de instalação e módulo financeiro (tarefa 2.3,
/// decisão E6): mesmos campos aditivos do login — estágios 0
/// a 3 autorizam com aviso, 422 só em suspenso (4) e
/// cancelado (5), sem contrato ou com a flag desligada o
/// resultado é idêntico ao anterior ao módulo (T2.3.1 a
/// T2.3.3). A recusa de instalação nova a partir da
/// tolerância é a tarefa 2.4, não esta.
/// </summary>
public class ValidarInstalacaoFinanceiroTests
{
    private static readonly Guid TipoInstalacao =
        Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid IdLicenca = Guid.NewGuid();
    private static readonly DateTime Vencimento = new(2026, 12, 10);

    private readonly IValidacaoLicencaRepository _validacaoRepo =
        Substitute.For<IValidacaoLicencaRepository>();
    private readonly ILicencaInstalacaoRepository _instalacaoRepo =
        Substitute.For<ILicencaInstalacaoRepository>();
    private readonly IValidacaoLogRepository _logRepo =
        Substitute.For<IValidacaoLogRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IClock _clock = Substitute.For<IClock>();

    private ValidarInstalacaoHandler CriarHandler() =>
        new(_validacaoRepo, _instalacaoRepo, _logRepo, _uow, _clock,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<
                ValidarInstalacaoHandler>>());

    private void Semear(bool flagAtiva, int diasAtraso)
    {
        _validacaoRepo.BuscarParaValidacaoAsync(
                IdLicenca, Arg.Any<CancellationToken>())
            .Returns(new LicencaValidacaoInfo(
                IdLicenca, Guid.NewGuid(), true, TipoInstalacao,
                null, null, null, null, null, 3,
                ModuloFinanceiroAtivo: flagAtiva,
                LicencaSuspensaFinanceiro: diasAtraso >= 15));
        _clock.UtcNow.Returns(
            Vencimento.AddDays(diasAtraso).AddHours(15));
        _validacaoRepo.BuscarReguaFinanceiraAsync(
                IdLicenca, Arg.Any<CancellationToken>())
            .Returns(new DadosReguaValidacao(
                "ativo", 3, 5, 6, 15, 15, 90,
                [new TituloAbertoRegua(
                    Guid.NewGuid(), 1, Vencimento, 27_000, "aberto")]));
        _instalacaoRepo.BuscarRegistradaAtivaAsync(
                IdLicenca, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new InstalacaoRegistradaResult(
                Guid.NewGuid(), IdLicenca, "MAQUINA-01",
                Vencimento, true));
    }

    // T2.3.2 — estágio 2 (tolerância): registrada autoriza com
    // aviso; recusar instalação nova é a tarefa 2.4.
    [Fact]
    public async Task Handle_Tolerancia_AutorizaComAviso()
    {
        Semear(flagAtiva: true, diasAtraso: 3);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-01"));

        var sucesso = resultado.Should()
            .BeOfType<ValidarInstalacaoResult.Sucesso>().Subject;
        sucesso.Financeiro!.Estagio.Should().Be(2);
        sucesso.Financeiro.StatusFinanceiro.Should().Be("tolerancia");
        sucesso.Financeiro.QuantidadeContratada.Should().Be(3);
        sucesso.Financeiro.PrazoXDias.Should().Be(15);
    }

    // T2.3.2 — estágio 4: suspensa com a mensagem-padrão.
    [Fact]
    public async Task Handle_Suspenso_RetornaMensagemPadrao()
    {
        Semear(flagAtiva: true, diasAtraso: 15);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-01"));

        var suspensa = resultado.Should()
            .BeOfType<ValidarInstalacaoResult.LicencaSuspensa>().Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.Mensagem.Should().Be("Licença suspensa.");
    }

    // T2.3.3 — flag desligada: autoriza sem campo financeiro
    // e sem consultar a régua.
    [Fact]
    public async Task Handle_FlagDesligada_SemFinanceiro()
    {
        Semear(flagAtiva: false, diasAtraso: 90);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-01"));

        var sucesso = resultado.Should()
            .BeOfType<ValidarInstalacaoResult.Sucesso>().Subject;
        sucesso.Financeiro.Should().BeNull();
        await _validacaoRepo.DidNotReceive().BuscarReguaFinanceiraAsync(
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
