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
/// Validação de instalação e módulo financeiro (tarefas 2.3
/// e 2.4, decisão E6): mesmos campos aditivos do login —
/// estágios 0 a 3 autorizam quem já está registrado, com
/// aviso; 422 em suspenso (4) e cancelado (5); sem contrato
/// o resultado é idêntico ao anterior ao módulo
/// (T2.3.1 a T2.3.3) e com contrato a régua vale sempre,
/// sem controle de flag. Do estágio 2 em
/// diante, instalação nova é recusada com motivo financeiro
/// (T2.4.1), mas a troca de máquina — liberar a antiga e
/// registrar a nova, decisão 0.3/B1 — continua permitida.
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

    private void Semear(int diasAtraso)
    {
        _validacaoRepo.BuscarParaValidacaoAsync(
                IdLicenca, Arg.Any<CancellationToken>())
            .Returns(new LicencaValidacaoInfo(
                IdLicenca, Guid.NewGuid(), true, TipoInstalacao,
                null, null, null, null, null, 3,
                LicencaSuspensaFinanceiro: diasAtraso >= 15));
        _clock.UtcNow.Returns(
            Vencimento.AddDays(diasAtraso).AddHours(15));
        _validacaoRepo.BuscarReguaFinanceiraAsync(
                IdLicenca, Arg.Any<CancellationToken>())
            .Returns(new DadosReguaValidacao(
                "ativo", 3, 5, 6, 15, 15, 90,
                [new TituloAbertoRegua(
                    Guid.NewGuid(), 1, Vencimento, 27_000, "aberto")],
                // Aplicação automática já gravada pelo job
                // da tarefa 5.4 (H2) na data do setup.
                EstagioConfirmado: diasAtraso >= 15 ? 4
                    : diasAtraso > 5 ? 3 : null));
        _instalacaoRepo.BuscarRegistradaAtivaAsync(
                IdLicenca, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new InstalacaoRegistradaResult(
                Guid.NewGuid(), IdLicenca, "MAQUINA-01",
                Vencimento, true));
    }

    // T2.3.2/T2.4.1 — estágio 2 (tolerância): registrada
    // autoriza com aviso; quem é recusada é a instalação nova.
    [Fact]
    public async Task Handle_Tolerancia_AutorizaComAviso()
    {
        Semear(diasAtraso: 3);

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
        Semear(diasAtraso: 15);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-01"));

        var suspensa = resultado.Should()
            .BeOfType<ValidarInstalacaoResult.LicencaSuspensa>().Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.Mensagem.Should().Be("Licença suspensa.");
    }

    // Sem controle de flag: com contrato vencido além da
    // suspensão, a régua é consultada e a registrada recebe
    // suspensa, como qualquer conta.
    [Fact]
    public async Task Handle_VencidoAlemDaSuspensao_RetornaSuspensa()
    {
        Semear(diasAtraso: 90);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-01"));

        var suspensa = resultado.Should()
            .BeOfType<ValidarInstalacaoResult.LicencaSuspensa>().Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        await _validacaoRepo.Received(1).BuscarReguaFinanceiraAsync(
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private void SemearMaquinaNova(
        int diasAtraso, bool trocaDisponivel = false)
    {
        Semear(diasAtraso);
        _instalacaoRepo.BuscarRegistradaAtivaAsync(
                IdLicenca, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((InstalacaoRegistradaResult?)null);
        _instalacaoRepo.ContarAtivasAsync(
                IdLicenca, Arg.Any<CancellationToken>())
            .Returns(1);
        _instalacaoRepo.ConsumirTrocaDisponivelAsync(
                IdLicenca, Arg.Any<CancellationToken>())
            .Returns(trocaDisponivel);
    }

    // T2.4.1 — estágio 2 (tolerância): instalação nova é
    // recusada com o status financeiro, mesmo com vaga livre
    // (1 de 3 registradas) — distinto do limite atingido.
    [Fact]
    public async Task Handle_NovaEmTolerancia_RecusadaFinanceiro()
    {
        SemearMaquinaNova(diasAtraso: 3);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-NOVA"));

        var recusada = resultado.Should().BeOfType<
            ValidarInstalacaoResult.InstalacaoNovaRecusadaFinanceiro>()
            .Subject;
        recusada.Financeiro.Estagio.Should().Be(2);
        recusada.Financeiro.StatusFinanceiro.Should().Be("tolerancia");
        recusada.Financeiro.DiasAtraso.Should().Be(3);
        await _instalacaoRepo.DidNotReceive().InserirRegistradaAsync(
            Arg.Any<Domain.Entities.LicencaInstalacaoRegistrada>(),
            Arg.Any<CancellationToken>());
    }

    // T2.4.1 — estágio 3 (restrito): nova continua recusada;
    // registrada segue validando com aviso.
    [Fact]
    public async Task Handle_Restrito_NovaRecusadaRegistradaValida()
    {
        SemearMaquinaNova(diasAtraso: 10);

        var nova = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-NOVA"));
        nova.Should().BeOfType<
                ValidarInstalacaoResult.InstalacaoNovaRecusadaFinanceiro>()
            .Which.Financeiro.Estagio.Should().Be(3);

        Semear(diasAtraso: 10);
        var registrada = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-01"));
        registrada.Should()
            .BeOfType<ValidarInstalacaoResult.Sucesso>()
            .Which.Financeiro!.Estagio.Should().Be(3);
    }

    // T2.4.1 — estágio 1 (vencido, primeiro dia): instalação
    // nova ainda registra; a recusa começa na tolerância.
    [Fact]
    public async Task Handle_NovaEmVencido_Registra()
    {
        SemearMaquinaNova(diasAtraso: 1);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-NOVA"));

        var sucesso = resultado.Should()
            .BeOfType<ValidarInstalacaoResult.Sucesso>().Subject;
        sucesso.JaRegistrada.Should().BeFalse();
        sucesso.Financeiro!.Estagio.Should().Be(1);
    }

    // Troca de máquina (0.3/B1, decisão de Carlos em
    // 13/12/2026): com crédito de liberação disponível, o
    // registro em tolerância é substituição do posto, não
    // instalação nova — permitido.
    [Fact]
    public async Task Handle_TrocaDeMaquinaEmTolerancia_Permitida()
    {
        SemearMaquinaNova(
            diasAtraso: 3, trocaDisponivel: true);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-NOVA"));

        var sucesso = resultado.Should()
            .BeOfType<ValidarInstalacaoResult.Sucesso>().Subject;
        sucesso.JaRegistrada.Should().BeFalse();
        sucesso.Financeiro!.Estagio.Should().Be(2);
        await _instalacaoRepo.Received(1).InserirRegistradaAsync(
            Arg.Any<Domain.Entities.LicencaInstalacaoRegistrada>(),
            Arg.Any<CancellationToken>());
    }

    // Sem controle de flag: instalação nova com o título
    // vencido além do cancelamento recebe suspensa, sem
    // registrar — a régua vale para qualquer conta.
    [Fact]
    public async Task Handle_NovaVencidaAlemDoCancelamento_RetornaSuspensa()
    {
        SemearMaquinaNova(diasAtraso: 90);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarInstalacaoCommand(IdLicenca, "MAQUINA-NOVA"));

        var suspensa = resultado.Should()
            .BeOfType<ValidarInstalacaoResult.LicencaSuspensa>().Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        await _instalacaoRepo.DidNotReceive().InserirRegistradaAsync(
            Arg.Any<Domain.Entities.LicencaInstalacaoRegistrada>(),
            Arg.Any<CancellationToken>());
    }
}
