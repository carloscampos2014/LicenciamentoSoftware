using System.Text;
using System.Text.Json;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace LicenciamentoSoftware.Api.Controllers;

/// <summary>
/// Webhook do provedor Pix (Fase 4, tarefa 4.4,
/// issue #299; decisão G4). É o único endpoint
/// público novo da fase — quem chama é o provedor,
/// sem sessão de usuário; a autenticação é a
/// assinatura validada no serviço com o segredo do
/// dono da cobrança. A URL é a mesma que a tela
/// Provedor Pix mostra desde a 4.2 para o vendedor
/// cadastrar no painel dele.
///
/// Defesas da porta: rate limit por IP, corpo com
/// teto de tamanho e só identificadores lidos do
/// JSON — valor e estado vêm da consulta ao
/// provedor, nunca do corpo (G4). Resposta genérica
/// igual para assinatura inválida e cobrança
/// desconhecida, sem vazar se ela existe. Nenhum
/// link público de fatura (F4 continua valendo).
/// </summary>
[ApiController]
[Route("financeiro/provedor-pix/webhook")]
public sealed class WebhookProvedorController(
    IWebhookProvedorService webhook) : ControllerBase
{
    // Notificação do provedor é um JSON pequeno de
    // identificadores; teto folgado sem abrir porta
    // para corpo gigante na VM de 951 MB.
    private const int TamanhoMaximoCorpo = 16 * 1024;

    private readonly IWebhookProvedorService _webhook =
        webhook;

    [HttpPost("{provedor}")]
    [AllowAnonymous]
    [EnableRateLimiting("webhook-provedor")]
    [RequestSizeLimit(TamanhoMaximoCorpo)]
    public async Task<IActionResult> Receber(
        string provedor, CancellationToken ct)
    {
        // Só o provedor integrado tem webhook; rota de
        // outro nome não é nossa e não registra nada.
        if (!string.Equals(
                provedor, "mercado-pago",
                StringComparison.OrdinalIgnoreCase))
            return NotFound();

        var corpo = await LerCorpoLimitadoAsync(ct);
        if (corpo is null)
            return StatusCode(
                StatusCodes.Status413PayloadTooLarge);

        var notificacao = Interpretar(
            corpo,
            Request.Headers["x-request-id"].ToString(),
            Request.Headers["x-signature"].ToString());
        if (notificacao is null)
        {
            // JSON ilegível nem identificador tem para
            // registrar: recusa genérica, sem efeito.
            return BadRequest(new
            {
                Erro = "Notificação inválida.",
            });
        }

        var resultado = await _webhook.ProcessarAsync(
            notificacao, ct);
        return resultado.Resultado switch
        {
            ResultadoWebhookProvedor.Aceito
                or ResultadoWebhookProvedor.Duplicado =>
                Ok(new { Recebido = true }),
            ResultadoWebhookProvedor.ConsultaFalhou =>
                StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    new { Erro = "Tente novamente." }),
            _ => StatusCode(
                StatusCodes.Status401Unauthorized,
                new { Erro = "Notificação rejeitada." }),
        };
    }

    private async Task<string?> LerCorpoLimitadoAsync(
        CancellationToken ct)
    {
        if (Request.ContentLength is > TamanhoMaximoCorpo)
            return null;
        using var leitor = new StreamReader(
            Request.Body, Encoding.UTF8);
        var buffer = new char[TamanhoMaximoCorpo + 1];
        var lidos = 0;
        while (lidos <= TamanhoMaximoCorpo)
        {
            var n = await leitor.ReadAsync(
                buffer.AsMemory(
                    lidos, buffer.Length - lidos),
                ct);
            if (n == 0)
                break;
            lidos += n;
        }
        return lidos > TamanhoMaximoCorpo
            ? null
            : new string(buffer, 0, lidos);
    }

    /// <summary>
    /// Lê só os identificadores da notificação
    /// (id do evento, id do recurso em data.id, tipo)
    /// — o resto do corpo é ignorado de propósito.
    /// Id numérico e id texto são aceitos: o provedor
    /// já mandou dos dois jeitos. Nulo quando o JSON
    /// é ilegível.
    /// </summary>
    internal static NotificacaoWebhookProvedor? Interpretar(
        string corpo, string? idRequisicao,
        string? assinatura)
    {
        try
        {
            using var documento = JsonDocument.Parse(corpo);
            var raiz = documento.RootElement;
            if (raiz.ValueKind != JsonValueKind.Object)
                return null;

            string? idRecurso = null;
            if (raiz.TryGetProperty("data", out var dados)
                && dados.ValueKind == JsonValueKind.Object
                && dados.TryGetProperty("id", out var idDados))
            {
                idRecurso = TextoDe(idDados);
            }

            return new NotificacaoWebhookProvedor(
                Provedor: "mercado_pago",
                IdEvento: raiz.TryGetProperty(
                        "id", out var idEvento)
                    ? TextoDe(idEvento)
                    : null,
                IdRecurso: idRecurso,
                Tipo: raiz.TryGetProperty(
                        "type", out var tipo)
                    ? TextoDe(tipo)
                    : raiz.TryGetProperty(
                            "action", out var acao)
                        ? TextoDe(acao)
                        : null,
                IdRequisicao: VazioParaNulo(idRequisicao),
                Assinatura: VazioParaNulo(assinatura));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TextoDe(JsonElement elemento) =>
        elemento.ValueKind switch
        {
            JsonValueKind.String =>
                VazioParaNulo(elemento.GetString()),
            JsonValueKind.Number =>
                elemento.GetRawText(),
            _ => null,
        };

    private static string? VazioParaNulo(string? texto) =>
        string.IsNullOrWhiteSpace(texto)
            ? null
            : texto.Trim();
}
