using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Jobs;

/// <summary>
/// Job diário que aplica os estágios 3 (restrito) e 4
/// (suspenso) da régua de inadimplência (Fase 5, tarefa
/// 5.4, issue #306; decisão H2). Automação da plataforma
/// para todos os contratos do módulo financeiro, sem flag
/// nem interruptor do vendedor e sem confirmação — a
/// parte da issue que pedia flag própria fica substituída
/// pela H2. Cancelamento (5) nunca é automático (H5).
///
/// Agendado no Hangfire às 00:55 America/Sao_Paulo,
/// depois da conferência no provedor (00:50, tarefa 4.6)
/// e antes dos avisos (01:00, tarefa 3.3): pagamento que
/// o webhook perdeu já baixou na conferência e não gera
/// suspensão indevida, e o aviso do dia já sai contando o
/// estágio aplicado. A data de referência é o "hoje"
/// nesse fuso (E7), calculada do relógio injetado. Rodar
/// duas vezes no mesmo dia não duplica efeito nem trilha,
/// e estágio automático nunca entra antes do aviso de
/// tolerância tentado (tarefa 3.3).
/// </summary>
public sealed class AplicarEstagiosAutomaticosJob : IScheduledJob
{
    public string Nome => "AplicarEstagiosAutomaticos";

    private readonly AplicacaoEstagiosAutomaticosService _servico;
    private readonly IClock _clock;
    private readonly ILogger<AplicarEstagiosAutomaticosJob> _logger;

    private static readonly Action<ILogger, string, int, int, int, int, int, Exception?>
        _logConcluido =
            LoggerMessage.Define<string, int, int, int, int, int>(
                LogLevel.Information,
                new EventId(1, "AplicarEstagiosAutomaticos_Concluido"),
                "[AplicarEstagiosAutomaticos] Data de referência {DataReferencia}: {Contratos} contrato(s) varrido(s), {Aplicados} estágio(s) 3/4 aplicado(s), {JaAplicados} já aplicado(s), {SemAviso} barrado(s) sem aviso de tolerância, {Falhas} falha(s) isolada(s).");

    public AplicarEstagiosAutomaticosJob(
        AplicacaoEstagiosAutomaticosService servico,
        IClock clock,
        ILogger<AplicarEstagiosAutomaticosJob> logger)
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
                DateTime.SpecifyKind(_clock.UtcNow, DateTimeKind.Utc)));
        var resultado = await _servico.ExecutarAsync(
            referencia, cancellationToken);
        _logConcluido(_logger,
            referencia.ToString(
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture),
            resultado.ContratosVarridos,
            resultado.Aplicados,
            resultado.JaAplicados,
            resultado.SemAvisoTolerancia,
            resultado.Falhas,
            null);
    }
}
