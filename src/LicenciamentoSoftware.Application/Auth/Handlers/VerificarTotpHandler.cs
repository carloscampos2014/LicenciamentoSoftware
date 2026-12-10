using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Auth.Commands;
using LicenciamentoSoftware.Application.Auth.Results;
using LicenciamentoSoftware.Application.Auth.Security;
using System.Security.Claims;
using System.Security.Cryptography;

namespace LicenciamentoSoftware.Application.Auth.Handlers;

public sealed class VerificarTotpHandler
{
    private readonly IUsuarioRepository _usuarioRepository;
    private readonly ITotpService _totpService;
    private readonly IJwtTokenService _jwtService;
    private readonly IRefreshTokenRepository _refreshTokenRepository;
    private readonly IProtetorSegredoTotp _protetor;
    private readonly IUnitOfWork _uow;
    private readonly IClock _clock;
    private readonly ILoginAttemptTracker _attemptTracker;

    public VerificarTotpHandler(
        IUsuarioRepository usuarioRepository,
        ITotpService totpService,
        IJwtTokenService jwtService,
        IRefreshTokenRepository refreshTokenRepository,
        IProtetorSegredoTotp protetor,
        IUnitOfWork uow,
        IClock clock,
        ILoginAttemptTracker? attemptTracker = null)
    {
        _usuarioRepository = usuarioRepository;
        _totpService = totpService;
        _jwtService = jwtService;
        _refreshTokenRepository = refreshTokenRepository;
        _protetor = protetor;
        _uow = uow;
        _clock = clock;
        // Parâmetro opcional para não quebrar testes existentes; em produção o
        // tracker vem do DI (singleton em memória).
        _attemptTracker = attemptTracker ?? new InMemoryLoginAttemptTracker(clock);
    }

    public async Task<AuthResult> HandleAsync(
        VerificarTotpCommand command,
        CancellationToken cancellationToken = default)
    {
        // Valida o token temporário de desafio e extrai o ID do usuário.
        // Exige o papel "Desafio2FA" (achado 3): um JWT de sessão completa
        // não pode ser usado como token de desafio (defesa contra confusão
        // de token — mesmo padrão de DefinirSenhaInicialHandler).
        var principal = _jwtService.ValidarToken(command.TokenTemporario);
        if (principal is null)
            return new AuthResult.TotpInvalido("Token de desafio inválido ou expirado.");

        var papel = principal.FindFirst("role")?.Value
                 ?? principal.FindFirst(ClaimTypes.Role)?.Value;
        if (papel != "Desafio2FA")
            return new AuthResult.TotpInvalido("Token de desafio inválido ou expirado.");

        var sub = principal.FindFirst("sub")?.Value
               ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (!Guid.TryParse(sub, out var idUsuario))
            return new AuthResult.TotpInvalido("Token de desafio inválido ou expirado.");

        // Lockout progressivo por usuário (achado 6): o código TOTP tem só
        // 6 dígitos; sem lockout, 1 milhão de combinações caberia em poucas
        // horas mesmo com o rate limit por IP.
        var chave = idUsuario.ToString();
        var bloqueioRestante = _attemptTracker.BloqueioRestante(chave);
        if (bloqueioRestante is not null)
            return new AuthResult.BloqueadoTemporariamente(bloqueioRestante.Value);

        var usuario = await _usuarioRepository
            .BuscarPorIdAsync(idUsuario, cancellationToken);

        if (usuario is null || !usuario.Ativo)
            return new AuthResult.TotpInvalido("Usuário não encontrado ou inativo.");

        if (usuario.TotpSecretHash is null)
            return new AuthResult.TotpInvalido("2FA não está habilitado para este usuário.");

        // O segredo persistido é o valor protegido (achado 2); segredos legados
        // em texto claro são aceitos e reescritos cifrados após o uso.
        string segredo;
        bool eraLegado;
        try
        {
            (segredo, eraLegado) = _protetor.Desproteger(usuario.TotpSecretHash);
        }
        catch (CryptographicException)
        {
            return new AuthResult.TotpInvalido("Código TOTP inválido.");
        }

        if (!_totpService.Validar(segredo, command.Codigo))
        {
            _attemptTracker.RegistrarFalha(chave);
            return new AuthResult.TotpInvalido("Código TOTP inválido.");
        }

        // Proteção contra replay (achado 10): o mesmo código não pode ser
        // reutilizado dentro da janela de validade. Mesma mensagem de erro
        // para não vazar o motivo da rejeição.
        var codigoNovo = await _usuarioRepository.RegistrarCodigoTotpUsadoAsync(
            usuario.Id, command.Codigo, cancellationToken);
        if (!codigoNovo)
            return new AuthResult.TotpInvalido("Código TOTP inválido.");

        // Código válido e aceito — limpa o histórico de falhas de TOTP.
        _attemptTracker.RegistrarSucesso(chave);

        // Upgrade preguiçoso do segredo legado (achado 2): best-effort — se a
        // reescrita falhar, o login continua válido e o segredo legado será
        // atualizado na próxima verificação bem-sucedida.
        if (eraLegado)
            await TentarAtualizarSegredoProtegidoAsync(usuario.Id, segredo, cancellationToken);

        // TOTP válido — emite JWT completo
        var papelUsuario = await _usuarioRepository
            .BuscarPapelAsync(usuario.Id, cancellationToken);

        var tokenPar = _jwtService.GerarTokenPar(
            usuario.Id, usuario.IdCliente, usuario.Nome, papelUsuario, usuario.Email);

        // Persiste apenas o SHA-256 do refresh token (achado 1)
        await _refreshTokenRepository.SalvarAsync(
            usuario.Id,
            TokenHashHelper.Sha256Hex(tokenPar.RefreshToken),
            _clock.UtcNow.AddDays(30),
            cancellationToken);

        return new AuthResult.Sucesso(
            tokenPar.AccessToken,
            tokenPar.RefreshToken,
            tokenPar.AccessTokenExpiracao,
            usuario.Nome,
            papelUsuario);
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
