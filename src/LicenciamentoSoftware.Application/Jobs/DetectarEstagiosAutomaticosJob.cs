using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Jobs;

/// <summary>
/// Job diário da detecção automática dos estágios 1
/// (vencido) e 2 (tolerância) da régua de inadimplência
/// (Fase 3, tarefa 3.2, issue #291; decisões F1/F7).
/// Automação da plataforma para todos os contratos do
/// módulo financeiro, sem interruptor do vendedor e sem
/// confirmação (F1/F7); estágios 3 a 5 seguem a E2,
/// intocados. Agendado no Hangfire de madrugada em
/// America/Sao_Paulo, depois da geração de títulos da
/// tarefa 3.1 (ordem da spec 4.1); a data de referência é
/// o "hoje" nesse fuso (E7), calculada do relógio
/// injetado. Rodar duas vezes no mesmo dia não duplica
/// trilha nem marco (idempotência do serviço). Nenhum
/// e-mail sai nesta tarefa — avisos são a 3.3.
/// </summary>
public sealed class DetectarEstagiosAutomaticosJob : IScheduledJob
{
    public string Nome => "DetectarEstagiosAutomaticos";

    private readonly DeteccaoEstagiosAutomaticosService _servico;
    private readonly IClock _clock;
    private readonly ILogger<DetectarEstagiosAutomaticosJob> _logger;

    private static readonly Action<ILogger, string, int, int, int, int, Exception?> _logConcluido =
        LoggerMessage.Define<string, int, int, int, int>(LogLevel.Information,
            new EventId(1, "DetectarEstagiosAutomaticos_Concluido"),
            "[DetectarEstagiosAutomaticos] Data de referência {DataReferencia}: {Contratos} contrato(s) varrido(s), {Transicoes} transição(ões) 1/2 registrada(s), {Retornos} retorno(s) a a_vencer, {Falhas} falha(s) isolada(s).");

    public DetectarEstagiosAutomaticosJob(
        DeteccaoEstagiosAutomaticosService servico,
        IClock clock,
        ILogger<DetectarEstagiosAutomaticosJob> logger)
    {
        _servico = servico;
        _clock = clock;
        _logger = logger;
    }

    public async Task ExecuteAsync(CancellationToken cancellationToken = default)
    {
        var referencia = ReguaInadimplencia.DataReferencia(
            new DateTimeOffset(
                DateTime.SpecifyKind(_clock.UtcNow, DateTimeKind.Utc)));
        var resultado = await _servico.ExecutarAsync(
            referencia, cancellationToken);
        _logConcluido(_logger,
            referencia.ToString(
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture),
            resultado.ContratosVarridos,
            resultado.TransicoesRegistradas,
            resultado.RetornosRegistrados,
            resultado.Falhas,
            null);
    }
}
