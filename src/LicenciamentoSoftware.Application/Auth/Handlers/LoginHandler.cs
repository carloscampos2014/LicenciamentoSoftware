using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Auth.Commands;
using LicenciamentoSoftware.Application.Auth.Results;
using LicenciamentoSoftware.Application.Auth.Security;
using LicenciamentoSoftware.Application.Cliente.Abstractions;

namespace LicenciamentoSoftware.Application.Auth.Handlers;

public sealed class LoginHandler
{
    private readonly IUsuarioRepository _usuarioRepository;
    private readonly IPasswordHasher _passwordHasher;
    private readonly IJwtTokenService _jwtService;
    private readonly IRefreshTokenRepository _refreshTokenRepository;
    private readonly IClienteRepository _clienteRepository;
    private readonly IClock _clock;
    private readonly ILoginAttemptTracker _attemptTracker;

    // Token temporário de desafio 2FA expira em 5 minutos
    private static readonly TimeSpan _desafioExpiracao = TimeSpan.FromMinutes(5);

    public LoginHandler(
        IUsuarioRepository usuarioRepository,
        IPasswordHasher passwordHasher,
        IJwtTokenService jwtService,
        IRefreshTokenRepository refreshTokenRepository,
        IClienteRepository clienteRepository,
        IClock clock,
        ILoginAttemptTracker? attemptTracker = null)
    {
        _usuarioRepository = usuarioRepository;
        _passwordHasher = passwordHasher;
        _jwtService = jwtService;
        _refreshTokenRepository = refreshTokenRepository;
        _clienteRepository = clienteRepository;
        _clock = clock;
        // Parâmetro opcional para não quebrar testes existentes; em produção o
        // tracker vem do DI (singleton em memória).
        _attemptTracker = attemptTracker ?? new InMemoryLoginAttemptTracker(clock);
    }

    public async Task<AuthResult> HandleAsync(
        LoginCommand command,
        CancellationToken cancellationToken = default)
    {
        // Lockout progressivo por conta (achado 6): verificado antes do BCrypt
        // para não gastar custo de hash em conta bloqueada. Só registra falha
        // quando o usuário existe — e-mail inexistente não alimenta o contador
        // de nenhuma conta real.
        var bloqueioRestante = _attemptTracker.BloqueioRestante(command.Email);
        if (bloqueioRestante is not null)
            return new AuthResult.BloqueadoTemporariamente(bloqueioRestante.Value);

        var usuario = await _usuarioRepository
            .BuscarPorEmailAsync(command.Email, cancellationToken);

        if (usuario is null || !usuario.Ativo)
            return new AuthResult.Negado("Credenciais inválidas.");

        // Conta anonimizada (LGPD): senha_hash vazia — oferece criação de nova senha
        if (string.IsNullOrEmpty(usuario.SenhaHash))
        {
            // Token temporário de 5 min (papel "DefinirSenha"), não JWT de sessão.
            var tokenTemp = _jwtService.GerarTokenTemporario(
                usuario.Id, usuario.IdCliente, usuario.Nome, "DefinirSenha",
                _desafioExpiracao, usuario.Email);
            return new AuthResult.SemSenha(tokenTemp.AccessToken);
        }

        if (!_passwordHasher.Verificar(command.Senha, usuario.SenhaHash))
        {
            _attemptTracker.RegistrarFalha(command.Email);
            return new AuthResult.Negado("Credenciais inválidas.");
        }

        // Senha correta — limpa o histórico de falhas (o 2FA, se houver,
        // tem seu próprio contador em VerificarTotpHandler).
        _attemptTracker.RegistrarSucesso(command.Email);

        // Verifica se a empresa (tenant) do usuário está ativa.
        // Conta encerrada: usuários ficam desativados mas verificamos o cliente
        // como defesa em profundidade — impede login mesmo que um usuário tenha
        // sido reativado manualmente sem restaurar o cliente.
        var cliente = await _clienteRepository.BuscarPorIdAsync(usuario.IdCliente, cancellationToken);
        if (cliente is null || !cliente.Ativo)
            return new AuthResult.Negado("Credenciais inválidas.");

        // Se 2FA habilitado, emite token temporário de desafio (5 min)
        if (usuario.TotpSecretHash is not null)
        {
            // Token temporário contém apenas o ID do usuário — não é JWT completo
            var tokenPar = _jwtService.GerarTokenTemporario(
                usuario.Id, usuario.IdCliente, usuario.Nome, "Desafio2FA",
                _desafioExpiracao, usuario.Email);

            return new AuthResult.Requer2FA(tokenPar.AccessToken);
        }

        return await EmitirTokenCompletoAsync(usuario, cancellationToken);
    }

    internal async Task<AuthResult> EmitirTokenCompletoAsync(
        Domain.Entities.Usuario usuario,
        CancellationToken cancellationToken)
    {
        // Busca o papel do usuário no repositório
        var papel = await _usuarioRepository
            .BuscarPapelAsync(usuario.Id, cancellationToken);

        var tokenPar = _jwtService.GerarTokenPar(
            usuario.Id, usuario.IdCliente, usuario.Nome, papel, usuario.Email);

        var expiracao = _clock.UtcNow.AddDays(30);

        // Persiste apenas o SHA-256 do refresh token (achado 1);
        // o valor bruto só é devolvido ao cliente nesta resposta.
        await _refreshTokenRepository.SalvarAsync(
            usuario.Id, TokenHashHelper.Sha256Hex(tokenPar.RefreshToken),
            expiracao, cancellationToken);

        return new AuthResult.Sucesso(
            tokenPar.AccessToken,
            tokenPar.RefreshToken,
            tokenPar.AccessTokenExpiracao,
            usuario.Nome,
            papel);
    }
}
