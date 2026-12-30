using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Infrastructure.ProvedorPix;

/// <summary>
/// Implementação Mercado Pago da porta de provedor Pix
/// (Fase 4, tarefa 4.1; provedor escolhido na decisão
/// 0.5), usando a API de Orders:
/// POST /v1/orders cria a cobrança com
/// external_reference própria e validade no fim do
/// vencimento (G1), GET /v1/orders/{id} consulta e
/// POST /v1/orders/{id}/cancel cancela. A assinatura
/// do webhook é HMAC-SHA256 no cabeçalho x-signature.
///
/// Ambiente de teste e produção usam a mesma API: o
/// que muda é a credencial do vendedor (G7). Nenhuma
/// credencial é registrada em log; erro do provedor
/// volta traduzido, nunca como exceção crua. Chamada
/// que falha por rede, tempo esgotado ou 5xx é
/// repetida uma vez com a mesma chave de idempotência,
/// sem duplicar a cobrança.
/// </summary>
public sealed class MercadoPagoProvedorPix : IProvedorPix
{
    private static readonly JsonSerializerOptions OpcoesJson =
        new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private const int Tentativas = 2;
    private const int ReferenciaMaxima = 64;

    // A API limita expiration_time a 3600 horas; a
    // antecedência da fatura é de 5 ou 10 dias (F2),
    // então validade maior que isso é pedido inválido,
    // não cobrança para clampar em silêncio.
    private static readonly TimeSpan ValidadeMaxima =
        TimeSpan.FromHours(3600);

    private static readonly Action<ILogger, string, string,
        Exception?> _logFalhaRede =
        LoggerMessage.Define<string, string>(
            LogLevel.Warning,
            new EventId(1, "ProvedorPix_FalhaRede"),
            "Falha de rede ao chamar o provedor Pix "
            + "({Metodo} {Caminho}).");

    private readonly HttpClient _http;
    private readonly IClock _relogio;
    private readonly ILogger<MercadoPagoProvedorPix> _log;
    private readonly TimeSpan _tempoLimite;
    private readonly TimeSpan _esperaEntreTentativas;

    // Construtor de produção: é o que o cliente HTTP
    // tipado (AddHttpClient) deve usar. Sem o atributo,
    // a fábrica não sabe escolher entre este e o
    // construtor longo de testes e a resolução falha
    // em tempo de execução (500 em /financeiro/titulos,
    // 30/12/2026).
    [ActivatorUtilitiesConstructor]
    public MercadoPagoProvedorPix(
        HttpClient http,
        IClock relogio,
        ILogger<MercadoPagoProvedorPix> log)
        : this(http, relogio, log,
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(500))
    {
    }

    /// <summary>
    /// Construtor com tempo limite e espera entre
    /// tentativas configuráveis (testes usam valores
    /// curtos; produção usa o construtor padrão).
    /// </summary>
    public MercadoPagoProvedorPix(
        HttpClient http,
        IClock relogio,
        ILogger<MercadoPagoProvedorPix> log,
        TimeSpan tempoLimite,
        TimeSpan esperaEntreTentativas)
    {
        _http = http;
        _relogio = relogio;
        _log = log;
        _tempoLimite = tempoLimite;
        _esperaEntreTentativas = esperaEntreTentativas;
    }

    public string Nome => "Mercado Pago";

    public async Task<ResultadoProvedor<CobrancaProvedor>>
        CriarCobrancaAsync(
            CredencialProvedor credencial,
            NovaCobrancaPix cobranca,
            CancellationToken cancellationToken = default)
    {
        var invalido = ValidarNovaCobranca(cobranca);
        if (invalido is not null)
            return ResultadoProvedor.Falha<CobrancaProvedor>(invalido);

        var agora = new DateTimeOffset(
            _relogio.UtcNow, TimeSpan.Zero);
        var validade = cobranca.ValidadeAte - agora;
        if (validade <= TimeSpan.Zero
            || validade > ValidadeMaxima)
        {
            return ResultadoProvedor.Falha<CobrancaProvedor>(
                new ErroProvedor(
                    TipoErroProvedor.RequisicaoInvalida,
                    "Validade da cobrança fora do intervalo "
                    + "aceito pelo provedor (até o vencimento, "
                    + "no máximo 150 dias).",
                    null, null));
        }

        var valor = FormatarValor(cobranca.ValorCentavos);
        var corpo = new
        {
            type = "online",
            external_reference = cobranca.Referencia,
            total_amount = valor,
            description = cobranca.Descricao,
            expiration_time = FormatarDuracao(validade),
            payer = new { email = cobranca.EmailPagador },
            transactions = new
            {
                payments = new[]
                {
                    new
                    {
                        amount = valor,
                        payment_method = new
                        {
                            id = "pix",
                            type = "bank_transfer",
                        },
                        date_of_expiration =
                            cobranca.ValidadeAte.ToString(
                                "yyyy-MM-dd'T'HH:mm:ss.fffzzz",
                                CultureInfo.InvariantCulture),
                    },
                },
            },
        };

        return await EnviarOrdemAsync(
            credencial,
            HttpMethod.Post,
            "v1/orders",
            corpo,
            cobranca.ChaveIdempotencia,
            cancellationToken);
    }

    public Task<ResultadoProvedor<CobrancaProvedor>>
        ConsultarCobrancaAsync(
            CredencialProvedor credencial,
            string idProvedor,
            CancellationToken cancellationToken = default) =>
        EnviarOrdemAsync(
            credencial,
            HttpMethod.Get,
            $"v1/orders/{Uri.EscapeDataString(idProvedor)}",
            null,
            null,
            cancellationToken);

    public Task<ResultadoProvedor<CobrancaProvedor>>
        CancelarCobrancaAsync(
            CredencialProvedor credencial,
            string idProvedor,
            CancellationToken cancellationToken = default) =>
        EnviarOrdemAsync(
            credencial,
            HttpMethod.Post,
            $"v1/orders/{Uri.EscapeDataString(idProvedor)}/cancel",
            null,
            Guid.NewGuid().ToString(),
            cancellationToken);

    public async Task<ResultadoProvedor<bool>>
        TestarConexaoAsync(
            CredencialProvedor credencial,
            CancellationToken cancellationToken = default)
    {
        var resposta = await EnviarAsync(
            credencial, HttpMethod.Get, "users/me",
            null, null, cancellationToken);
        return resposta.Erro is null
            ? ResultadoProvedor.Ok(true)
            : ResultadoProvedor.Falha<bool>(resposta.Erro);
    }

    public bool ValidarAssinaturaWebhook(
        string segredoWebhook,
        string idRecurso,
        string? idRequisicao,
        string? cabecalhoAssinatura)
    {
        if (string.IsNullOrWhiteSpace(segredoWebhook)
            || string.IsNullOrWhiteSpace(idRecurso)
            || string.IsNullOrWhiteSpace(cabecalhoAssinatura))
            return false;

        string? ts = null;
        string? v1 = null;
        foreach (var parte in cabecalhoAssinatura.Split(','))
        {
            var igual = parte.IndexOf('=', StringComparison.Ordinal);
            if (igual <= 0)
                continue;
            var chave = parte[..igual].Trim();
            var valor = parte[(igual + 1)..].Trim();
            if (chave == "ts")
                ts = valor;
            else if (chave == "v1")
                v1 = valor;
        }

        if (string.IsNullOrWhiteSpace(ts)
            || string.IsNullOrWhiteSpace(v1))
            return false;

        var manifesto = string.IsNullOrWhiteSpace(idRequisicao)
            ? $"id:{idRecurso};ts:{ts};"
            : $"id:{idRecurso};request-id:{idRequisicao};ts:{ts};";

        using var hmac = new HMACSHA256(
            Encoding.UTF8.GetBytes(segredoWebhook));
        var calculado = Convert.ToHexString(
            hmac.ComputeHash(
                Encoding.UTF8.GetBytes(manifesto)))
            .ToLowerInvariant();

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(calculado),
            Encoding.UTF8.GetBytes(v1.ToLowerInvariant()));
    }

    private async Task<ResultadoProvedor<CobrancaProvedor>>
        EnviarOrdemAsync(
            CredencialProvedor credencial,
            HttpMethod metodo,
            string caminho,
            object? corpo,
            string? chaveIdempotencia,
            CancellationToken cancellationToken)
    {
        var resposta = await EnviarAsync(
            credencial, metodo, caminho, corpo,
            chaveIdempotencia, cancellationToken);
        if (resposta.Erro is not null)
            return ResultadoProvedor.Falha<CobrancaProvedor>(resposta.Erro);

        var cobranca = LerOrdem(resposta.Corpo!);
        return cobranca is null
            ? ResultadoProvedor.Falha<CobrancaProvedor>(
                new ErroProvedor(
                    TipoErroProvedor.RespostaInvalida,
                    "O provedor respondeu sem os dados da "
                    + "cobrança.",
                    resposta.CodigoHttp, null))
            : ResultadoProvedor.Ok(cobranca);
    }

    private sealed record RespostaHttp(
        int? CodigoHttp, string? Corpo, ErroProvedor? Erro);

    private async Task<RespostaHttp> EnviarAsync(
        CredencialProvedor credencial,
        HttpMethod metodo,
        string caminho,
        object? corpo,
        string? chaveIdempotencia,
        CancellationToken cancellationToken)
    {
        ErroProvedor? ultimoErro = null;

        for (var tentativa = 1;
             tentativa <= Tentativas;
             tentativa++)
        {
            if (tentativa > 1
                && _esperaEntreTentativas > TimeSpan.Zero)
            {
                await Task.Delay(
                    _esperaEntreTentativas, cancellationToken);
            }

            using var limite =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken);
            limite.CancelAfter(_tempoLimite);

            try
            {
                using var requisicao =
                    new HttpRequestMessage(metodo, caminho);
                requisicao.Headers.Authorization =
                    new AuthenticationHeaderValue(
                        "Bearer", credencial.AccessToken);
                if (!string.IsNullOrWhiteSpace(chaveIdempotencia))
                {
                    requisicao.Headers.Add(
                        "X-Idempotency-Key", chaveIdempotencia);
                }
                if (corpo is not null)
                {
                    requisicao.Content = new StringContent(
                        JsonSerializer.Serialize(corpo, OpcoesJson),
                        Encoding.UTF8,
                        "application/json");
                }

                using var resposta = await _http.SendAsync(
                    requisicao, limite.Token);
                var texto = await resposta.Content
                    .ReadAsStringAsync(limite.Token);

                if (resposta.IsSuccessStatusCode)
                {
                    return new RespostaHttp(
                        (int)resposta.StatusCode, texto, null);
                }

                ultimoErro = TraduzirErroHttp(
                    resposta.StatusCode, texto);
                if (!EhTransitorio(resposta.StatusCode))
                {
                    return new RespostaHttp(
                        (int)resposta.StatusCode, null, ultimoErro);
                }
            }
            catch (OperationCanceledException)
                when (!cancellationToken.IsCancellationRequested)
            {
                ultimoErro = new ErroProvedor(
                    TipoErroProvedor.TempoEsgotado,
                    "O provedor não respondeu dentro do "
                    + "tempo limite.",
                    null, null);
            }
            catch (HttpRequestException ex)
            {
                _logFalhaRede(
                    _log, metodo.Method, caminho, ex);
                ultimoErro = new ErroProvedor(
                    TipoErroProvedor.ProvedorIndisponivel,
                    "Não foi possível falar com o provedor "
                    + "de Pix.",
                    null, null);
            }
        }

        return new RespostaHttp(null, null, ultimoErro);
    }

    private static bool EhTransitorio(HttpStatusCode codigo) =>
        codigo == HttpStatusCode.TooManyRequests
        || (int)codigo >= 500;

    private static ErroProvedor TraduzirErroHttp(
        HttpStatusCode codigo, string corpo)
    {
        string? mensagemProvedor = null;
        string? codigoProvedor = null;
        try
        {
            using var documento = JsonDocument.Parse(corpo);
            var raiz = documento.RootElement;
            if (raiz.ValueKind == JsonValueKind.Object)
            {
                mensagemProvedor = LerTexto(raiz, "message");
                codigoProvedor = LerTexto(raiz, "error");
            }
        }
        catch (JsonException)
        {
            // Corpo de erro ilegível: vale o código HTTP.
        }

        var tipo = codigo switch
        {
            HttpStatusCode.Unauthorized
                or HttpStatusCode.Forbidden =>
                TipoErroProvedor.CredencialInvalida,
            HttpStatusCode.NotFound =>
                TipoErroProvedor.NaoEncontrada,
            HttpStatusCode.TooManyRequests =>
                TipoErroProvedor.ProvedorIndisponivel,
            _ when (int)codigo >= 500 =>
                TipoErroProvedor.ProvedorIndisponivel,
            _ => TipoErroProvedor.RequisicaoInvalida,
        };

        var mensagem = tipo switch
        {
            TipoErroProvedor.CredencialInvalida =>
                "O provedor recusou a credencial do vendedor.",
            TipoErroProvedor.NaoEncontrada =>
                "Cobrança não encontrada no provedor.",
            TipoErroProvedor.ProvedorIndisponivel =>
                "O provedor de Pix está indisponível no "
                + "momento.",
            _ => "O provedor recusou o pedido.",
        };
        if (!string.IsNullOrWhiteSpace(mensagemProvedor))
            mensagem = $"{mensagem} ({mensagemProvedor})";

        return new ErroProvedor(
            tipo, mensagem, (int)codigo, codigoProvedor);
    }

    private static CobrancaProvedor? LerOrdem(string corpo)
    {
        try
        {
            using var documento = JsonDocument.Parse(corpo);
            var raiz = documento.RootElement;
            var id = LerTexto(raiz, "id");
            var referencia = LerTexto(raiz, "external_reference");
            if (string.IsNullOrWhiteSpace(id)
                || referencia is null)
                return null;

            var status = LerTexto(raiz, "status");
            var detalhe = LerTexto(raiz, "status_detail");
            var valor = LerCentavos(raiz, "total_amount") ?? 0;
            var pago = LerCentavos(raiz, "total_paid_amount");

            string? copiaECola = null;
            string? qrBase64 = null;
            string? idTransacao = null;
            DateTimeOffset? validade = null;

            if (raiz.TryGetProperty(
                    "transactions", out var transacoes)
                && transacoes.TryGetProperty(
                    "payments", out var pagamentos)
                && pagamentos.ValueKind == JsonValueKind.Array
                && pagamentos.GetArrayLength() > 0)
            {
                var pagamento = pagamentos[0];
                idTransacao = LerTexto(pagamento, "id");
                pago ??= LerCentavos(pagamento, "paid_amount");
                if (LerTexto(pagamento, "date_of_expiration")
                        is { } expiracao
                    && DateTimeOffset.TryParse(
                        expiracao,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var expiraEm))
                {
                    validade = expiraEm;
                }

                if (pagamento.TryGetProperty(
                        "payment_method", out var metodo))
                {
                    copiaECola = LerTexto(metodo, "qr_code");
                    qrBase64 = LerTexto(
                        metodo, "qr_code_base64");
                    idTransacao ??= LerTexto(metodo, "e2e_id");
                }
            }

            return new CobrancaProvedor(
                id,
                referencia,
                TraduzirEstado(status, detalhe),
                valor,
                pago,
                copiaECola,
                qrBase64,
                idTransacao,
                validade,
                status,
                detalhe);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static EstadoCobrancaProvedor TraduzirEstado(
        string? status, string? detalhe)
    {
        var texto = $"{status}/{detalhe}".ToLowerInvariant();
        if (texto.Contains("refund", StringComparison.Ordinal)
            || texto.Contains("charged_back", StringComparison.Ordinal)
            || texto.Contains("chargeback", StringComparison.Ordinal))
            return EstadoCobrancaProvedor.Estornada;
        if (texto.Contains("accredited", StringComparison.Ordinal)
            || status == "processed"
            || status == "approved"
            || status == "paid")
            return EstadoCobrancaProvedor.Paga;
        if (texto.Contains("expired", StringComparison.Ordinal))
            return EstadoCobrancaProvedor.Expirada;
        if (texto.Contains("cancel", StringComparison.Ordinal))
            return EstadoCobrancaProvedor.Cancelada;
        if (status is "created" or "processing"
            or "action_required" or "pending"
            or "in_process")
            return EstadoCobrancaProvedor.Pendente;
        return EstadoCobrancaProvedor.Desconhecido;
    }

    private static ErroProvedor? ValidarNovaCobranca(
        NovaCobrancaPix cobranca)
    {
        string? problema = null;
        if (string.IsNullOrWhiteSpace(cobranca.Referencia)
            || cobranca.Referencia.Length > ReferenciaMaxima
            || cobranca.Referencia.Any(c =>
                !char.IsAsciiLetterOrDigit(c)
                && c is not ('-' or '_')))
        {
            problema =
                "Referência da cobrança inválida para o "
                + "provedor (até 64 caracteres, letras, "
                + "números, hífen e sublinhado).";
        }
        else if (cobranca.ValorCentavos <= 0)
        {
            problema = "Valor da cobrança deve ser positivo.";
        }
        else if (string.IsNullOrWhiteSpace(
                     cobranca.EmailPagador)
                 || !cobranca.EmailPagador.Contains('@', StringComparison.Ordinal))
        {
            problema =
                "E-mail do pagador é obrigatório para a "
                + "cobrança Pix.";
        }
        else if (string.IsNullOrWhiteSpace(
                     cobranca.ChaveIdempotencia))
        {
            problema =
                "Chave de idempotência é obrigatória para "
                + "não duplicar a cobrança.";
        }

        return problema is null
            ? null
            : new ErroProvedor(
                TipoErroProvedor.RequisicaoInvalida,
                problema, null, null);
    }

    private static string FormatarValor(long centavos) =>
        (centavos / 100m).ToString(
            "0.00", CultureInfo.InvariantCulture);

    private static string FormatarDuracao(TimeSpan duracao)
    {
        // ISO 8601 duration, no mínimo 30 segundos
        // (mínimo da API) e sem fração.
        var segundos = Math.Max(
            30, (long)Math.Ceiling(duracao.TotalSeconds));
        var dias = segundos / 86400;
        var resto = segundos % 86400;
        var horas = resto / 3600;
        var minutos = resto % 3600 / 60;
        var seg = resto % 60;

        var texto = new StringBuilder("P");
        if (dias > 0)
            texto.Append(CultureInfo.InvariantCulture,
                $"{dias}D");
        texto.Append('T');
        if (horas > 0)
            texto.Append(CultureInfo.InvariantCulture,
                $"{horas}H");
        if (minutos > 0)
            texto.Append(CultureInfo.InvariantCulture,
                $"{minutos}M");
        if (seg > 0 || (dias == 0 && horas == 0
                        && minutos == 0))
        {
            texto.Append(CultureInfo.InvariantCulture,
                $"{seg}S");
        }
        return texto.ToString();
    }

    private static string? LerTexto(
        JsonElement elemento, string propriedade) =>
        elemento.ValueKind == JsonValueKind.Object
        && elemento.TryGetProperty(propriedade, out var valor)
        && valor.ValueKind == JsonValueKind.String
            ? valor.GetString()
            : null;

    private static long? LerCentavos(
        JsonElement elemento, string propriedade)
    {
        if (elemento.ValueKind != JsonValueKind.Object
            || !elemento.TryGetProperty(
                propriedade, out var valor))
            return null;

        decimal? numero = valor.ValueKind switch
        {
            JsonValueKind.String when decimal.TryParse(
                valor.GetString(),
                NumberStyles.Number,
                CultureInfo.InvariantCulture,
                out var deTexto) => deTexto,
            JsonValueKind.Number when valor.TryGetDecimal(
                out var deNumero) => deNumero,
            _ => null,
        };

        return numero is null
            ? null
            : (long)Math.Round(
                numero.Value * 100m,
                MidpointRounding.AwayFromZero);
    }
}
