using System.Globalization;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Jobs;

/// <summary>
/// Job diário da conferência com o provedor (Fase 4,
/// tarefa 4.6, issue #301; decisão G4). Automação da
/// plataforma para todos os vendedores, sem
/// interruptor do vendedor (F1): é a reserva do
/// webhook — consulta as cobranças Pix recentes no
/// provedor e concilia pela mesma rotina da baixa
/// automática (4.5), inclusive detectando estorno e
/// revertendo a baixa (G6). Agendado de madrugada em
/// America/Sao_Paulo, depois da geração de títulos
/// (3.1), das cobranças Pix (4.3) e da detecção de
/// estágios (3.2), e antes dos avisos (3.3) — o
/// pagamento que o webhook perdeu baixa antes de o
/// aviso de cobrança do dia sair. Rodar duas vezes
/// não duplica baixa (trava da conciliação, 4.5).
/// </summary>
public sealed class ConferirCobrancasProvedorJob
    : IScheduledJob
{
    public string Nome => "ConferirCobrancasProvedor";

    private readonly ConferenciaProvedorService _servico;
    private readonly IClock _clock;
    private readonly ILogger<ConferirCobrancasProvedorJob>
        _logger;

    private static readonly Action<ILogger, string, string, Exception?>
        _logConcluido =
            LoggerMessage.Define<string, string>(
                LogLevel.Information,
                new EventId(
                    1, "ConferirCobrancasProvedor_Concluido"),
                "[ConferirCobrancasProvedor] Data de " +
                "referência {DataReferencia}: {Resumo}.");

    public ConferirCobrancasProvedorJob(
        ConferenciaProvedorService servico,
        IClock clock,
        ILogger<ConferirCobrancasProvedorJob> logger)
    {
        _servico = servico;
        _clock = clock;
        _logger = logger;
    }

    public async Task ExecuteAsync(
        CancellationToken cancellationToken = default)
    {
        var referencia = ReguaInadimplencia.DataReferencia(
            new DateTimeOffset(
                DateTime.SpecifyKind(
                    _clock.UtcNow, DateTimeKind.Utc)));
        var resultado = await _servico.ExecutarAsync(
            referencia, cancellationToken);
        _logConcluido(
            _logger,
            referencia.ToString(
                "yyyy-MM-dd", CultureInfo.InvariantCulture),
            string.Create(
                CultureInfo.InvariantCulture,
                $"{resultado.Candidatas} candidata(s), " +
                $"{resultado.Consultadas} consultada(s), " +
                $"{resultado.Baixas} baixa(s) " +
                $"automática(s), {resultado.Reversoes} " +
                $"reversão(ões) de estorno, " +
                $"{resultado.Fila} item(ns) de fila, " +
                $"{resultado.Encerradas} encerrada(s), " +
                $"{resultado.SemPagamento} sem " +
                $"pagamento, {resultado.Falhas} " +
                $"falha(s) isolada(s)"),
            null);
    }
}
