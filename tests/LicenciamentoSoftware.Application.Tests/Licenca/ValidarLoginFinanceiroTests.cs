using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Handlers;
using LicenciamentoSoftware.Application.Licenca.Results;
using NSubstitute;

namespace LicenciamentoSoftware.Application.Tests.Licenca;

/// <summary>
/// Fase 0 do módulo financeiro (tarefa 0.7): a validação só considera a
/// régua do contrato ativo com a flag do vendedor ligada. Com a flag
/// desligada, o resultado é idêntico ao anterior ao módulo (T0.7.2).
/// </summary>
public class ValidarLoginFinanceiroTests
{
    private static readonly Guid TipoPermanente = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid IdLicenca = Guid.NewGuid();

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
}
