using System.Data;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Results;
using LicenciamentoSoftware.Application.Licenca.Validators;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Licenca.Handlers;

/// <summary>
/// Valida o acesso de um usuário a uma licença.
/// </summary>
public sealed class ValidarLoginHandler
{
    private readonly IValidacaoLicencaRepository _validacaoRepo;
    private readonly ILicencaSessaoRepository _sessaoRepo;
    private readonly IValidacaoLogRepository _logRepo;
    private readonly IUnitOfWork _uow;
    private readonly IClock _clock;
    private readonly ValidarLoginValidator _validator;
    private readonly ILogger<ValidarLoginHandler> _logger;

    private static readonly Action<ILogger, Guid, Exception?> _logFalha =
        LoggerMessage.Define<Guid>(LogLevel.Warning,
            new EventId(1, "FalhaGravarLog"),
            "Falha ao gravar validacao_log para licença {IdLicenca}");

    public ValidarLoginHandler(
        IValidacaoLicencaRepository validacaoRepo,
        ILicencaSessaoRepository sessaoRepo,
        IValidacaoLogRepository logRepo,
        IUnitOfWork uow,
        IClock clock,
        ILogger<ValidarLoginHandler> logger)
    {
        _validacaoRepo = validacaoRepo;
        _sessaoRepo    = sessaoRepo;
        _logRepo       = logRepo;
        _uow           = uow;
        _clock         = clock;
        _logger        = logger;
        _validator     = new ValidarLoginValidator();
    }

    public async Task<ValidarLoginResult> HandleAsync(
        ValidarLoginCommand command,
        CancellationToken ct = default)
    {
        var validacao = await _validator.ValidateAsync(command, ct);
        if (!validacao.IsValid)
            return new ValidarLoginResult.Invalido(
                validacao.Errors.Select(e => e.ErrorMessage).ToList());

        var licenca = await _validacaoRepo.BuscarParaValidacaoAsync(command.IdLicenca, ct);
        if (licenca is null)
        {
            await GravarLogAsync(command.IdLicenca, TipoOperacaoValidacao.Login, "erro",
                MotivoErroValidacao.LicenceNaoEncontrada, command.IpOrigem, ct);
            return new ValidarLoginResult.LicencaNaoEncontrada();
        }

        if (!licenca.Ativo)
        {
            await GravarLogAsync(command.IdLicenca, TipoOperacaoValidacao.Login, "erro",
                MotivoErroValidacao.LicencaInativa, command.IpOrigem, ct);
            return new ValidarLoginResult.LicencaInativa();
        }

        // Módulo financeiro (tarefa 2.3, decisão E6): com a flag
        // do vendedor ligada e contrato financeiro, a resposta
        // ganha estágio, vencimento, quantidade contratada,
        // prazo X, dias de atraso e próximo marco. Estágios 0 a
        // 3 validam com aviso; 422 só em suspenso (4) e
        // cancelado (5), com a mensagem-padrão. Sem contrato ou
        // com a flag desligada, o resultado é idêntico ao de
        // antes do módulo (T2.3.1/T2.3.3). O efeito acompanha o
        // estágio calculado, como a suspensão automática desde
        // a tarefa 0.7; a confirmação do vendedor é a 2.6.
        var financeiro = await StatusFinanceiroValidacao.ObterAsync(
            _validacaoRepo, licenca, _clock.UtcNow, ct);
        if (financeiro is { Estagio: >= 4 })
        {
            var cancelada = financeiro.Estagio >= 5;
            await GravarLogAsync(command.IdLicenca, TipoOperacaoValidacao.Login, "erro",
                cancelada
                    ? MotivoErroValidacao.LicencaCancelada
                    : MotivoErroValidacao.LicencaSuspensa,
                command.IpOrigem, ct);
            return cancelada
                ? new ValidarLoginResult.LicencaCancelada(financeiro)
                : new ValidarLoginResult.LicencaSuspensa(financeiro);
        }
        if (financeiro is null
            && licenca.ModuloFinanceiroAtivo
            && licenca.LicencaSuspensaFinanceiro)
        {
            // Contrato sem régua legível: mantém a suspensão
            // automática da tarefa 0.7, sem campos aditivos.
            await GravarLogAsync(command.IdLicenca, TipoOperacaoValidacao.Login, "erro",
                MotivoErroValidacao.LicencaSuspensa, command.IpOrigem, ct);
            return new ValidarLoginResult.LicencaSuspensa();
        }

        if (licenca.IdTipoLicenca == TiposLicencaIds.Permanente)
        {
            await GravarLogAsync(command.IdLicenca, TipoOperacaoValidacao.Login, "sucesso",
                null, command.IpOrigem, ct);
            return new ValidarLoginResult.Sucesso(IdSessao: null, financeiro);
        }

        if (licenca.IdTipoLicenca == TiposLicencaIds.Periodo)
        {
            var r = ValidarPeriodo(licenca, financeiro);
            var motivo = r is ValidarLoginResult.LicencaExpirada ? MotivoErroValidacao.LicencaExpirada : null;
            await GravarLogAsync(command.IdLicenca, TipoOperacaoValidacao.Login,
                motivo is null ? "sucesso" : "erro", motivo, command.IpOrigem, ct);
            return r;
        }

        if (licenca.IdTipoLicenca == TiposLicencaIds.Usuarios)
            return await ValidarUsuariosAsync(licenca, command.IdentificadorUsuario,
                command.IpOrigem, financeiro, ct);

        await GravarLogAsync(command.IdLicenca, TipoOperacaoValidacao.Login, "erro",
            MotivoErroValidacao.InstalacaoInvalida, command.IpOrigem, ct);
        return new ValidarLoginResult.TipoLicencaIncompativel(
            "Licença Por Instalação não suporta validação de login. Use o endpoint POST /validacao/instalacao.",
            financeiro);
    }

    private ValidarLoginResult ValidarPeriodo(
        LicencaValidacaoInfo licenca,
        StatusFinanceiroValidacao? financeiro)
    {
        if (licenca.DataFim is null || licenca.DataFim.Value < _clock.UtcNow)
            return new ValidarLoginResult.LicencaExpirada(financeiro);
        return new ValidarLoginResult.Sucesso(IdSessao: null, financeiro);
    }

    private async Task<ValidarLoginResult> ValidarUsuariosAsync(
        LicencaValidacaoInfo licenca,
        string identificadorUsuario,
        string? ipOrigem,
        StatusFinanceiroValidacao? financeiro,
        CancellationToken ct)
    {
        var quantidadeMaxima     = licenca.QuantidadeMaximaUsuarios!.Value;
        var maxSessoesPorUsuario = licenca.MaxSessoesPorUsuario!.Value;

        await _uow.BeginAsync(IsolationLevel.Serializable, ct);
        try
        {
            var totalAtivas = await _sessaoRepo.ContarUsuariosDistintosAtivosPorLicencaAsync(licenca.Id, ct);
            if (totalAtivas >= quantidadeMaxima)
            {
                await _uow.RollbackAsync(ct);
                await GravarLogAsync(licenca.Id, TipoOperacaoValidacao.Login, "erro",
                    MotivoErroValidacao.LimiteExcedido, ipOrigem, ct);
                return new ValidarLoginResult.LimiteUsuariosAtingido(quantidadeMaxima, financeiro);
            }

            var sessoesDoUsuario = await _sessaoRepo.ContarAtivasPorUsuarioAsync(
                licenca.Id, identificadorUsuario, ct);
            if (sessoesDoUsuario >= maxSessoesPorUsuario)
            {
                await _uow.RollbackAsync(ct);
                await GravarLogAsync(licenca.Id, TipoOperacaoValidacao.Login, "erro",
                    MotivoErroValidacao.LimiteExcedido, ipOrigem, ct);
                return new ValidarLoginResult.LimiteSessionsPorUsuarioAtingido(maxSessoesPorUsuario, financeiro);
            }

            Domain.Entities.LicencaSessao sessao;
            try { sessao = Domain.Entities.LicencaSessao.Criar(licenca.Id, identificadorUsuario); }
            catch (Domain.Exceptions.DomainException ex)
            {
                await _uow.RollbackAsync(ct);
                return new ValidarLoginResult.Invalido([ex.Message]);
            }

            await _sessaoRepo.InserirAsync(sessao, ct);
            await _uow.CommitAsync(ct);

            await GravarLogAsync(licenca.Id, TipoOperacaoValidacao.Login, "sucesso",
                null, ipOrigem, ct);
            return new ValidarLoginResult.Sucesso(IdSessao: sessao.Id, financeiro);
        }
        catch { await _uow.RollbackAsync(ct); throw; }
    }

    private async Task GravarLogAsync(
        Guid idLicenca, string tipoOperacao, string resultado,
        string? motivoErro, string? ipOrigem, CancellationToken ct)
    {
        try
        {
            await _logRepo.InserirAsync(idLicenca, tipoOperacao, resultado,
                motivoErro, ipOrigem, ct);
        }
        catch (Exception ex) { _logFalha(_logger, idLicenca, ex); }
    }
}
