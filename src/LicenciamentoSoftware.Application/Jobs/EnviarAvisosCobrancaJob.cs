using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Jobs;

/// <summary>
/// Job diário dos avisos automáticos de cobrança nos
/// marcos fixos da régua (Fase 3, tarefa 3.3, issue
/// #292; decisões F1/F3/F7). Automação da plataforma
/// para todos os contratos do módulo financeiro, sem
/// interruptor do vendedor (F1). Agendado no Hangfire
/// de madrugada em America/Sao_Paulo, depois da geração
/// de títulos (3.1) e da detecção de estágios (3.2) —
/// ordem da spec 4.1: gera, detecta, avisa. A data de
/// referência é o "hoje" nesse fuso (E7), calculada do
/// relógio injetado. Rodar duas vezes no mesmo dia não
/// duplica aviso (idempotência do serviço).
/// </summary>
public sealed class EnviarAvisosCobrancaJob : IScheduledJob
{
    public string Nome => "EnviarAvisosCobranca";

    private readonly AvisosCobrancaService _servico;
    private readonly IClock _clock;
    private readonly ILogger<EnviarAvisosCobrancaJob> _logger;

    private static readonly Action<ILogger, string, int, int, int, int, int, Exception?> _logConcluido =
        LoggerMessage.Define<string, int, int, int, int, int>(LogLevel.Information,
            new EventId(1, "EnviarAvisosCobranca_Concluido"),
            "[EnviarAvisosCobranca] Data de referência {DataReferencia}: {Contratos} contrato(s) varrido(s), {Enviados} aviso(s) enviado(s), {FalhasEnvio} falha(s) de envio registrada(s), {Suprimidos} suprimido(s) por opt-out, {Falhas} falha(s) isolada(s).");

    public EnviarAvisosCobrancaJob(
        AvisosCobrancaService servico,
        IClock clock,
        ILogger<EnviarAvisosCobrancaJob> logger)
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
            resultado.Enviados,
            resultado.FalhasEnvio,
            resultado.Suprimidos,
            resultado.Falhas,
            null);
    }
}
