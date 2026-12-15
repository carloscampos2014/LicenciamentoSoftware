using System.Globalization;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Jobs;

/// <summary>
/// Job diário das cobranças Pix (Fase 4, tarefa 4.3,
/// issue #298; decisões G1/G2). Automação da
/// plataforma para todos os vendedores com o módulo
/// ligado e credencial ativa, sem interruptor do
/// vendedor (F1): cria a cobrança da fatura que
/// nasceu sem Pix ou cuja criação falhou, tentando
/// de novo enquanto o título não venceu, e expira/
/// cancela a pendente cujo título venceu ou fechou.
/// Agendado de madrugada em America/Sao_Paulo,
/// depois da geração de títulos (3.1) e antes dos
/// avisos (3.3) — o aviso do dia já leva o QR no PDF
/// anexado. Rodar duas vezes não duplica cobrança
/// (uma por título + chave de idempotência).
/// </summary>
public sealed class CriarCobrancasPixJob : IScheduledJob
{
    public string Nome => "CriarCobrancasPix";

    private readonly CobrancaPixService _servico;
    private readonly IClock _clock;
    private readonly ILogger<CriarCobrancasPixJob> _logger;

    private static readonly Action<ILogger, string, int, int, int, int, Exception?>
        _logConcluido =
            LoggerMessage.Define<string, int, int, int, int>(
                LogLevel.Information,
                new EventId(1, "CriarCobrancasPix_Concluido"),
                "[CriarCobrancasPix] Data de referência {DataReferencia}: {Candidatas} fatura(s) candidata(s), {Concluidas} cobrança(s) com QR, {Encerradas} encerrada(s), {Falhas} falha(s) isolada(s).");

    public CriarCobrancasPixJob(
        CobrancaPixService servico,
        IClock clock,
        ILogger<CriarCobrancasPixJob> logger)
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
            resultado.Candidatas,
            resultado.Concluidas,
            resultado.Encerradas,
            resultado.Falhas,
            null);
    }
}
