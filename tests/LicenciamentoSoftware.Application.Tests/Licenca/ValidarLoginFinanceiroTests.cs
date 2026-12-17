using FluentAssertions;
using LicenciamentoSoftware.Api.Controllers;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Handlers;
using LicenciamentoSoftware.Application.Licenca.Results;
using LicenciamentoSoftware.Domain.ValueObjects;
using NSubstitute;
using System.Text.Json;

namespace LicenciamentoSoftware.Application.Tests.Licenca;

/// <summary>
/// Validação e módulo financeiro: a régua do contrato só entra
/// com a flag do vendedor ligada (tarefa 0.7, T0.7.2) e, desde
/// a tarefa 2.3 (decisão E6), a resposta traz estágio,
/// vencimento, quantidade contratada e prazo X — estágios 0 a
/// 3 com aviso, 422 só em suspenso (4) e cancelado (5), sem
/// contrato idêntico ao anterior ao módulo (T2.3.1 a T2.3.3).
/// Contrato mensal de referência: título de R$ 270,00 vencido
/// em 10/12/2026, quantidade 3, prazos da sugestão 0.1
/// (carência 5, suspensão/X 15, cancelamento 90).
/// </summary>
public class ValidarLoginFinanceiroTests
{
    private static readonly Guid TipoPermanente = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid IdLicenca = Guid.NewGuid();

    private static readonly JsonSerializerOptions OpcoesJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly IValidacaoLicencaRepository _validacaoRepo =
        Substitute.For<IValidacaoLicencaRepository>();
    private readonly ILicencaSessaoRepository _sessaoRepo =
        Substitute.For<ILicencaSessaoRepository>();
    private readonly IValidacaoLogRepository _logRepo = Substitute.For<IValidacaoLogRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IClock _clock = Substitute.For<IClock>();

    private ValidarLoginHandler CriarHandler() =>
        new(_validacaoRepo, _sessaoRepo, _logRepo, _uow, _clock,
            Substitute.For<Microsoft.Extensions.Logging.ILogger<ValidarLoginHandler>>());

    private static LicencaValidacaoInfo LicencaInfo(bool flagAtiva, bool suspensaFinanceiro) =>
        new(IdLicenca, Guid.NewGuid(), true, TipoPermanente,
            null, null, null, null, null, null,
            ModuloFinanceiroAtivo: flagAtiva,
            LicencaSuspensaFinanceiro: suspensaFinanceiro);

    [Fact]
    public async Task Handle_FlagDesligada_IgnoraSuspensaoFinanceira()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: false, suspensaFinanceiro: true));

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        resultado.Should().BeOfType<ValidarLoginResult.Sucesso>();
    }

    [Fact]
    public async Task Handle_FlagLigadaSemSuspensao_Autoriza()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: true, suspensaFinanceiro: false));

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        resultado.Should().BeOfType<ValidarLoginResult.Sucesso>();
    }

    [Fact]
    public async Task Handle_FlagLigadaComSuspensao_RetornaLicencaSuspensa()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: true, suspensaFinanceiro: true));

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        resultado.Should().BeOfType<ValidarLoginResult.LicencaSuspensa>();
        await _logRepo.Received(1).InserirAsync(
            IdLicenca, TipoOperacaoValidacao.Login, "erro",
            MotivoErroValidacao.LicencaSuspensa, Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    private static readonly DateTime Vencimento = new(2026, 12, 10);

    private void SemearRegua(int diasAtraso, int? estagioConfirmado = null)
    {
        _clock.UtcNow.Returns(
            Vencimento.AddDays(diasAtraso).AddHours(15));
        _validacaoRepo.BuscarReguaFinanceiraAsync(
                IdLicenca, Arg.Any<CancellationToken>())
            .Returns(new DadosReguaValidacao(
                "ativo", 3, 5, 6, 15, 15, 90,
                [new TituloAbertoRegua(
                    Guid.NewGuid(), 1, Vencimento, 27_000, "aberto")],
                // Desde a H2 (tarefa 5.4), 3/4 só valem com a
                // aplicação automática gravada pelo job: o
                // setup grava o estágio que o job já aplicou
                // na data, salvo confirmação explícita (5).
                EstagioConfirmado: estagioConfirmado
                    ?? (diasAtraso >= 15 ? 4
                        : diasAtraso > 5 ? 3 : null)));
    }

    // T2.3.1/T2.3.2 — estágio 3 (restrito): autoriza com aviso
    // completo — estágio, status, vencimento, quantidade, X,
    // dias de atraso e próximo marco (a suspensão).
    [Fact]
    public async Task Handle_Restrito_AutorizaComAvisoFinanceiro()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: true, suspensaFinanceiro: false));
        SemearRegua(diasAtraso: 10);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        var sucesso = resultado.Should()
            .BeOfType<ValidarLoginResult.Sucesso>().Subject;
        sucesso.Financeiro.Should().NotBeNull();
        sucesso.Financeiro!.Estagio.Should().Be(3);
        sucesso.Financeiro.StatusFinanceiro.Should().Be("restrita");
        sucesso.Financeiro.Vencimento.Should().Be(Vencimento);
        sucesso.Financeiro.QuantidadeContratada.Should().Be(3);
        sucesso.Financeiro.PrazoXDias.Should().Be(15);
        sucesso.Financeiro.DiasAtraso.Should().Be(10);
        sucesso.Financeiro.ProximoMarcoEm.Should()
            .Be(Vencimento.AddDays(15));
        sucesso.Financeiro.Mensagem.Should().BeNull();
    }

    // T2.3.2 — estágio 4: suspensa com a mensagem-padrão.
    [Fact]
    public async Task Handle_Suspenso_RetornaMensagemPadrao()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: true, suspensaFinanceiro: true));
        SemearRegua(diasAtraso: 15);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        var suspensa = resultado.Should()
            .BeOfType<ValidarLoginResult.LicencaSuspensa>().Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.StatusFinanceiro.Should().Be("suspensa");
        suspensa.Financeiro.Mensagem.Should().Be("Licença suspensa.");
        suspensa.Financeiro.ProximoMarcoEm.Should()
            .Be(Vencimento.AddDays(90));
    }

    // T2.6.2/H5 — estágio 5 calculado sem confirmação:
    // devolve suspensa (aplicada pelo job) aguardando a
    // confirmação do cancelamento.
    [Fact]
    public async Task Handle_CancelamentoSemConfirmacao_SuspensaAguardando()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: true, suspensaFinanceiro: true));
        SemearRegua(diasAtraso: 90);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        var suspensa = resultado.Should()
            .BeOfType<ValidarLoginResult.LicencaSuspensa>().Subject;
        suspensa.Financeiro!.Estagio.Should().Be(4);
        suspensa.Financeiro.EstagioCalculado.Should().Be(5);
        suspensa.Financeiro.AguardandoConfirmacao.Should().BeTrue();
    }

    // T2.3.2 + 2.6 — estágio 5 confirmado: cancelada, com mensagem.
    [Fact]
    public async Task Handle_Cancelado_RetornaLicencaCancelada()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: true, suspensaFinanceiro: true));
        SemearRegua(diasAtraso: 90, estagioConfirmado: 5);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        var cancelada = resultado.Should()
            .BeOfType<ValidarLoginResult.LicencaCancelada>().Subject;
        cancelada.Financeiro!.Estagio.Should().Be(5);
        cancelada.Financeiro.StatusFinanceiro.Should().Be("cancelada");
        cancelada.Financeiro.Mensagem.Should().Be("Licença cancelada.");
        cancelada.Financeiro.ProximoMarcoEm.Should().BeNull();
        await _logRepo.Received(1).InserirAsync(
            IdLicenca, TipoOperacaoValidacao.Login, "erro",
            MotivoErroValidacao.LicencaCancelada, Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    // T2.3.1 — sem contrato financeiro: sucesso sem campos
    // aditivos, idêntico ao anterior ao módulo.
    [Fact]
    public async Task Handle_SemContrato_SucessoSemFinanceiro()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: true, suspensaFinanceiro: false));
        _validacaoRepo.BuscarReguaFinanceiraAsync(
                IdLicenca, Arg.Any<CancellationToken>())
            .Returns((DadosReguaValidacao?)null);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        var sucesso = resultado.Should()
            .BeOfType<ValidarLoginResult.Sucesso>().Subject;
        sucesso.Financeiro.Should().BeNull();
    }

    // T2.3.3 — flag desligada: a régua nem é consultada,
    // nenhum estágio vaza na resposta.
    [Fact]
    public async Task Handle_FlagDesligada_NaoConsultaRegua()
    {
        _validacaoRepo.BuscarParaValidacaoAsync(IdLicenca, Arg.Any<CancellationToken>())
            .Returns(LicencaInfo(flagAtiva: false, suspensaFinanceiro: true));
        SemearRegua(diasAtraso: 90);

        var resultado = await CriarHandler().HandleAsync(
            new ValidarLoginCommand(IdLicenca, "usuario@empresa.com"));

        var sucesso = resultado.Should()
            .BeOfType<ValidarLoginResult.Sucesso>().Subject;
        sucesso.Financeiro.Should().BeNull();
        await _validacaoRepo.DidNotReceive().BuscarReguaFinanceiraAsync(
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    // Contrato da resposta (E6): sem financeiro, o JSON não
    // traz campo novo nenhum; com financeiro, os nomes são os
    // documentados para os SDKs, datas sem hora.
    [Fact]
    public void Resposta_SemFinanceiro_CorpoIdenticoAoAtual()
    {

        var semContrato = JsonSerializer.Serialize(
            ValidacaoLoginResponse.De(
                new ValidarLoginResult.Sucesso(IdSessao: null)), OpcoesJson);
        semContrato.Should().Be(
            "{\"autorizado\":true,\"idSessao\":null}");

        var erroSemContrato = JsonSerializer.Serialize(
            ValidacaoErroResponse.De("Licença suspensa.", null), OpcoesJson);
        // O encoder padrão do System.Text.Json escapa o "ç"
        // como \u00E7 no fio (JSON válido, SDKs leem igual);
        // é o mesmo corpo de erro de antes do módulo.
        erroSemContrato.Should().Be(
            "{\"erro\":\"Licen\\u00E7a suspensa.\"}");
    }

    [Fact]
    public void Resposta_ComFinanceiro_CamposDaE6()
    {
        var financeiro = new StatusFinanceiroValidacao(
            3, "restrita", Vencimento, 3, 15, 10,
            Vencimento.AddDays(15), null);

        var json = JsonSerializer.Serialize(
            ValidacaoLoginResponse.De(
                new ValidarLoginResult.Sucesso(null, financeiro)), OpcoesJson);

        json.Should().Contain("\"estagio\":3");
        json.Should().Contain("\"statusFinanceiro\":\"restrita\"");
        json.Should().Contain("\"vencimento\":\"2026-12-10\"");
        json.Should().Contain("\"quantidadeContratada\":3");
        json.Should().Contain("\"prazoXDias\":15");
        json.Should().Contain("\"diasAtraso\":10");
        json.Should().Contain("\"proximoMarcoEm\":\"2026-12-25\"");
        json.Should().NotContain("mensagem");
    }
}
