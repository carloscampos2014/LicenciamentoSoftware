using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Jobs;

/// <summary>
/// Job diário da geração automática do título do próximo
/// período (Fase 3, tarefa 3.1, issue #290; decisões F1/F2).
/// Automação da plataforma para todos os contratos do módulo
/// financeiro, sem interruptor do vendedor (F1); a
/// antecedência de 10 ou 5 dias é a gravada em cada contrato
/// (F2). Agendado no Hangfire de madrugada em
/// America/Sao_Paulo; a data de referência é o "hoje" nesse
/// fuso (E7), calculada do relógio injetado. Rodar duas vezes
/// no mesmo dia não duplica título (idempotência do serviço).
/// Nenhum e-mail sai nesta tarefa — avisos são a 3.3.
/// </summary>
public sealed class GerarTitulosAutomaticosJob : IScheduledJob
{
    public string Nome => "GerarTitulosAutomaticos";

    private readonly GeracaoAutomaticaTitulosService _servico;
    private readonly IClock _clock;
    private readonly ILogger<GerarTitulosAutomaticosJob> _logger;

    private static readonly Action<ILogger, string, int, int, int, Exception?> _logConcluido =
        LoggerMessage.Define<string, int, int, int>(LogLevel.Information,
            new EventId(1, "GerarTitulosAutomaticos_Concluido"),
            "[GerarTitulosAutomaticos] Data de referência {DataReferencia}: {Contratos} contrato(s) varrido(s), {Gerados} título(s) gerado(s), {Falhas} falha(s) isolada(s).");

    public GerarTitulosAutomaticosJob(
        GeracaoAutomaticaTitulosService servico,
        IClock clock,
        ILogger<GerarTitulosAutomaticosJob> logger)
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
            resultado.TitulosGerados,
            resultado.Falhas,
            null);
    }
}
