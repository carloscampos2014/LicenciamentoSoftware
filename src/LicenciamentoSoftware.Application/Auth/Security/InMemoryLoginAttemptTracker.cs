using System.Collections.Concurrent;
using LicenciamentoSoftware.Application.Abstractions;

namespace LicenciamentoSoftware.Application.Auth.Security;

/// <summary>
/// Lockout progressivo em memória contra brute force de senha e de código TOTP.
///
/// Regra: 5 falhas em 10 minutos bloqueiam a chave; cada bloqueio sucessivo dura
/// mais (5, 15, 30 e 60 minutos, teto de 60). O sucesso limpa o histórico.
/// Falhas durante um bloqueio ativo não estendem o bloqueio — o relógio do
/// bloqueio não é reiniciado por novas tentativas.
///
/// Thread-safe (ConcurrentDictionary). O estado é por instância da API — ver
/// <see cref="ILoginAttemptTracker"/> para a limitação em multi-réplica.
/// </summary>
public sealed class InMemoryLoginAttemptTracker : ILoginAttemptTracker
{
    /// <summary>Falhas necessárias dentro da janela para ativar o bloqueio.</summary>
    public const int MaxFalhasAntesBloqueio = 5;

    /// <summary>Janela na qual as falhas são contadas.</summary>
    public static readonly TimeSpan JanelaFalhas = TimeSpan.FromMinutes(10);

    /// <summary>Durações progressivas de bloqueio por episódio (índice = nº de bloqueios anteriores).</summary>
    private static readonly TimeSpan[] DuracoesBloqueio =
    [
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromMinutes(60),
    ];

    private sealed record Estado(
        int Falhas,
        DateTime JanelaInicio,
        DateTime? BloqueadoAte,
        int Bloqueios);

    private readonly IClock _clock;
    private readonly ConcurrentDictionary<string, Estado> _estados = new(StringComparer.OrdinalIgnoreCase);

    public InMemoryLoginAttemptTracker(IClock clock)
    {
        _clock = clock;
    }

    public bool EstaBloqueado(string chave)
        => BloqueioRestante(chave) is not null;

    public TimeSpan? BloqueioRestante(string chave)
    {
        if (!_estados.TryGetValue(Normalizar(chave), out var estado))
            return null;

        if (estado.BloqueadoAte is null || estado.BloqueadoAte.Value <= _clock.UtcNow)
            return null;

        return estado.BloqueadoAte.Value - _clock.UtcNow;
    }

    public void RegistrarFalha(string chave)
    {
        var chaveNormalizada = Normalizar(chave);
        var agora = _clock.UtcNow;

        _estados.AddOrUpdate(
            chaveNormalizada,
            _ => new Estado(1, agora, null, 0),
            (_, estado) =>
            {
                // Bloqueio ativo: não conta nem estende — o relógio não reinicia.
                if (estado.BloqueadoAte is not null && estado.BloqueadoAte.Value > agora)
                    return estado;

                // Janela expirou (com ou sem bloqueio anterior): recomeça a contagem.
                var falhas = estado.BloqueadoAte is not null || agora - estado.JanelaInicio > JanelaFalhas
                    ? 1
                    : estado.Falhas + 1;
                var janelaInicio = falhas == 1 ? agora : estado.JanelaInicio;
                var bloqueios = estado.Bloqueios;

                DateTime? bloqueadoAte = null;
                if (falhas >= MaxFalhasAntesBloqueio)
                {
                    var duracao = DuracoesBloqueio[Math.Min(bloqueios, DuracoesBloqueio.Length - 1)];
                    bloqueadoAte = agora + duracao;
                    bloqueios++;
                    falhas = 0;
                }

                return new Estado(falhas, janelaInicio, bloqueadoAte, bloqueios);
            });
    }

    public void RegistrarSucesso(string chave)
        => _estados.TryRemove(Normalizar(chave), out _);

    private static string Normalizar(string chave)
        => chave.Trim().ToLowerInvariant();
}
