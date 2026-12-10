using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace LicenciamentoSoftware.Infrastructure.Security;

/// <summary>
/// Comparação de credenciais em tempo constante para os Basic Auth
/// do painel Admin e do dashboard do Hangfire.
/// </summary>
public static class BasicAuthGuard
{
    /// <summary>
    /// Compara duas credenciais em tempo constante: hasheia ambas com SHA-256
    /// (para não vazar o tamanho do valor esperado) e compara os hashes
    /// com <see cref="CryptographicOperations.FixedTimeEquals(ReadOnlySpan{byte}, ReadOnlySpan{byte})"/>.
    /// </summary>
    public static bool AreEqual(string fornecido, string esperado)
    {
        var hashFornecido = SHA256.HashData(Encoding.UTF8.GetBytes(fornecido));
        var hashEsperado  = SHA256.HashData(Encoding.UTF8.GetBytes(esperado));
        return CryptographicOperations.FixedTimeEquals(hashFornecido, hashEsperado);
    }
}

/// <summary>
/// Bloqueio após falhas repetidas de login (Basic Auth).
/// Thread-safe; registrado como Singleton no DI para sobreviver à
/// recriação dos handlers (o AuthenticationHandler é criado por request).
/// Após <see cref="MaxTentativas"/> falhas dentro da janela, a chave fica
/// bloqueada por <see cref="DuracaoBloqueio"/>.
/// </summary>
public sealed class LoginAttemptTracker
{
    public const int MaxTentativas = 5;
    public static readonly TimeSpan DuracaoBloqueio = TimeSpan.FromMinutes(15);

    private readonly record struct Tentativas(int Falhas, DateTimeOffset PrimeiraFalha, DateTimeOffset? BloqueadoAte);

    private readonly ConcurrentDictionary<string, Tentativas> _tentativas = new(StringComparer.Ordinal);

    public bool IsLockedOut(string chave)
    {
        if (!_tentativas.TryGetValue(chave, out var tentativa) || tentativa.BloqueadoAte is null)
            return false;

        if (DateTimeOffset.UtcNow >= tentativa.BloqueadoAte.Value)
        {
            _tentativas.TryRemove(chave, out _);
            return false;
        }

        return true;
    }

    public void RegisterFailure(string chave)
    {
        var agora = DateTimeOffset.UtcNow;
        _tentativas.AddOrUpdate(
            chave,
            _ => new Tentativas(1, agora, null),
            (_, tentativa) =>
            {
                // Janela expirou sem atingir o limite: reinicia a contagem.
                if (agora - tentativa.PrimeiraFalha > DuracaoBloqueio)
                    return new Tentativas(1, agora, null);

                var falhas = tentativa.Falhas + 1;
                return falhas >= MaxTentativas
                    ? new Tentativas(falhas, tentativa.PrimeiraFalha, agora.Add(DuracaoBloqueio))
                    : new Tentativas(falhas, tentativa.PrimeiraFalha, null);
            });
    }

    public void RegisterSuccess(string chave) => _tentativas.TryRemove(chave, out _);
}
