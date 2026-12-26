using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Common;

namespace LicenciamentoSoftware.Application.Auth.Handlers;

public abstract record AlterarSenhaResult
{
    public sealed record Sucesso : AlterarSenhaResult;
    public sealed record SenhaAtualIncorreta : AlterarSenhaResult;
    public sealed record UsuarioNaoEncontrado : AlterarSenhaResult;
    public sealed record Invalido(IReadOnlyList<string> Erros) : AlterarSenhaResult;
}

public sealed record AlterarSenhaCommand(
    Guid IdUsuario,
    string SenhaAtual,
    string NovaSenha,
    string ConfirmacaoNovaSenha);

/// <summary>
/// Altera a senha do usuário autenticado.
/// Valida a senha atual com BCrypt, define a nova senha, revoga todos os refresh tokens
/// para forçar re-login em todos os dispositivos e invalida qualquer link de
/// recuperação de senha pendente.
/// </summary>
public sealed class AlterarSenhaHandler
{
    private readonly IUsuarioRepository _usuarioRepository;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IRecuperacaoSenhaRepository _recuperacaoRepo;
    private readonly IUnitOfWork _uow;

    public AlterarSenhaHandler(
        IUsuarioRepository usuarioRepository,
        IPasswordHasher passwordHasher,
        IRecuperacaoSenhaRepository recuperacaoRepo,
        IUnitOfWork uow)
    {
        _usuarioRepository = usuarioRepository;
        _passwordHasher    = passwordHasher;
        _recuperacaoRepo   = recuperacaoRepo;
        _uow               = uow;
    }

    public async Task<AlterarSenhaResult> HandleAsync(
        AlterarSenhaCommand command,
        CancellationToken cancellationToken = default)
    {
        // 1. Validações básicas — mesma regra de senha forte dos demais fluxos
        // (PasswordRules: mínimo 8 caracteres, maiúscula, número e especial).
        var erros = new List<string>();
        if (!PasswordRules.IsSenhaForte(command.NovaSenha))
            erros.Add(PasswordRules.MensagemErro);
        if (command.NovaSenha != command.ConfirmacaoNovaSenha)
            erros.Add("A confirmação da nova senha não confere.");
        if (erros.Count > 0)
            return new AlterarSenhaResult.Invalido(erros);

        // 2. Buscar usuário
        var usuario = await _usuarioRepository.BuscarPorIdAsync(command.IdUsuario, cancellationToken);
        if (usuario is null || !usuario.Ativo)
            return new AlterarSenhaResult.UsuarioNaoEncontrado();

        // 3. Validar senha atual
        if (usuario.SenhaHash is null || !_passwordHasher.Verificar(command.SenhaAtual, usuario.SenhaHash))
            return new AlterarSenhaResult.SenhaAtualIncorreta();

        // 4. Calcular novo hash e persistir
        var novoHash = _passwordHasher.Hash(command.NovaSenha);

        await _uow.BeginAsync(cancellationToken: cancellationToken);
        try
        {
            await _usuarioRepository.DefinirSenhaAsync(command.IdUsuario, novoHash, cancellationToken);
            // Revoga todos os refresh tokens — força re-login em todos os dispositivos
            await _usuarioRepository.RevogarTodosRefreshTokensAsync(command.IdUsuario, cancellationToken);
            // Links de recuperação pendentes não sobrevivem à troca de senha
            await _recuperacaoRepo.InvalidarPendentesAsync(command.IdUsuario, cancellationToken);
            await _uow.CommitAsync(cancellationToken);
        }
        catch
        {
            await _uow.RollbackAsync(cancellationToken);
            throw;
        }

        return new AlterarSenhaResult.Sucesso();
    }
}
