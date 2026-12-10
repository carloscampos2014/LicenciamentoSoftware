using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Auth.Commands;
using System.Security.Cryptography;

namespace LicenciamentoSoftware.Application.Auth.Handlers;

public abstract record ConfirmarTotpResult
{
    /// <summary>Código válido — 2FA ativado com sucesso.</summary>
    public sealed record Sucesso : ConfirmarTotpResult;

    /// <summary>Código inválido ou expirado.</summary>
    public sealed record CodigoInvalido : ConfirmarTotpResult;

    /// <summary>Usuário não encontrado ou nenhum setup em andamento.</summary>
    public sealed record NaoEncontrado : ConfirmarTotpResult;
}

/// <summary>
/// Confirma o setup do 2FA validando o primeiro código TOTP.
/// Valida contra o segredo pendente e, se correto, move para totp_secret_hash
/// tornando o 2FA ativo. Só a partir deste momento o login passará a exigir TOTP.
/// </summary>
public sealed class ConfirmarTotpHandler
{
    private readonly IUsuarioRepository _usuarioRepository;
    private readonly ITotpService _totpService;
    private readonly IProtetorSegredoTotp _protetor;
    private readonly IUnitOfWork _uow;

    public ConfirmarTotpHandler(
        IUsuarioRepository usuarioRepository,
        ITotpService totpService,
        IProtetorSegredoTotp protetor,
        IUnitOfWork uow)
    {
        _usuarioRepository = usuarioRepository;
        _totpService = totpService;
        _protetor = protetor;
        _uow = uow;
    }

    public async Task<ConfirmarTotpResult> HandleAsync(
        ConfirmarTotpCommand command,
        CancellationToken cancellationToken = default)
    {
        // Busca o segredo pendente (não o definitivo)
        var segredoPendente = await _usuarioRepository
            .BuscarTotpPendenteAsync(command.IdUsuario, cancellationToken);

        if (segredoPendente is null)
            return new ConfirmarTotpResult.NaoEncontrado();

        // O segredo pendente persistido é o valor protegido (achado 2);
        // segredos legados em texto claro são aceitos.
        string segredo;
        bool eraLegado;
        try
        {
            (segredo, eraLegado) = _protetor.Desproteger(segredoPendente);
        }
        catch (CryptographicException)
        {
            return new ConfirmarTotpResult.CodigoInvalido();
        }

        // Valida o código contra o segredo pendente
        if (!_totpService.Validar(segredo, command.Codigo))
            return new ConfirmarTotpResult.CodigoInvalido();

        // Proteção contra replay (achado 10): o mesmo código não pode ser
        // reutilizado. Mesma mensagem de erro para não vazar o motivo.
        var codigoNovo = await _usuarioRepository.RegistrarCodigoTotpUsadoAsync(
            command.IdUsuario, command.Codigo, cancellationToken);
        if (!codigoNovo)
            return new ConfirmarTotpResult.CodigoInvalido();

        // Move pendente → definitivo (ativa o 2FA)
        var confirmado = await _usuarioRepository
            .ConfirmarTotpPendenteAsync(command.IdUsuario, cancellationToken);

        if (!confirmado)
            return new ConfirmarTotpResult.NaoEncontrado();

        // Upgrade preguiçoso do segredo legado (achado 2): o SQL acima copiou
        // o valor pendente para o definitivo; se era legado, reescreve cifrado.
        // Best-effort — se falhar, o 2FA continua ativo com o segredo legado
        // e será atualizado na próxima verificação bem-sucedida.
        if (eraLegado)
            await TentarAtualizarSegredoProtegidoAsync(command.IdUsuario, segredo, cancellationToken);

        return new ConfirmarTotpResult.Sucesso();
    }

    private async Task TentarAtualizarSegredoProtegidoAsync(
        Guid idUsuario, string segredo, CancellationToken cancellationToken)
    {
        try
        {
            await _uow.BeginAsync(cancellationToken: cancellationToken);
            try
            {
                await _usuarioRepository.AtualizarTotpSecretAsync(
                    idUsuario, _protetor.Proteger(segredo), cancellationToken);
                await _uow.CommitAsync(cancellationToken);
            }
            catch
            {
                await _uow.RollbackAsync(cancellationToken);
                throw;
            }
        }
        catch
        {
            // Best-effort: o segredo legado continua válido até a próxima tentativa.
        }
    }
}
