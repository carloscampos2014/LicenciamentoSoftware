using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Infrastructure.ProvedorPix;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Camada de provedor Pix (spec Fase 4, tarefa 4.1,
/// teste T4.1.1): cobrança de teste criada e consultada
/// pela camada, com referência própria, e erro do
/// provedor traduzido sem derrubar o chamador. O
/// provedor é um dublê HTTP fiel à API de Orders do
/// Mercado Pago — CI nunca chama o provedor de verdade
/// nem movimenta dinheiro; o ponta a ponta real é o
/// marco de saída na sandbox (T4.8.1).
/// </summary>
public class MercadoPagoProvedorPixTests
{
    private static readonly DateTime Agora =
        new(2025, 1, 31, 12, 0, 0, DateTimeKind.Utc);

    private static readonly CredencialProvedor Credencial =
        new(AmbienteProvedor.Teste, "token-de-teste", "segredo");

    private static NovaCobrancaPix CobrancaDeTeste() => new(
        Referencia: "titulo-42-fatura-00002",
        ValorCentavos: 27_000,
        EmailPagador: "cliente@exemplo.com.br",
        ValidadeAte: new DateTimeOffset(
            2025, 2, 10, 23, 59, 59,
            TimeSpan.FromHours(-3)),
        Descricao: "Fatura 02/2025",
        ChaveIdempotencia: "chave-titulo-42");

    private const string OrdemPendente = """
        {
          "id": "ORD01TESTE",
          "type": "online",
          "external_reference": "titulo-42-fatura-00002",
          "total_amount": "270.00",
          "status": "action_required",
          "status_detail": "waiting_transfer",
          "transactions": {
            "payments": [
              {
                "id": "PAY01TESTE",
                "amount": "270.00",
                "status": "action_required",
                "status_detail": "waiting_transfer",
                "date_of_expiration": "2025-02-10T23:59:59.000-03:00",
                "payment_method": {
                  "id": "pix",
                  "type": "bank_transfer",
                  "qr_code": "00020126copia-e-cola-de-teste",
                  "qr_code_base64": "aVBPUg=="
                }
              }
            ]
          }
        }
        """;

    private const string OrdemPaga = """
        {
          "id": "ORD01TESTE",
          "type": "online",
          "external_reference": "titulo-42-fatura-00002",
          "total_amount": "270.00",
          "total_paid_amount": "270.00",
          "status": "processed",
          "status_detail": "accredited",
          "transactions": {
            "payments": [
              {
                "id": "PAY01TESTE",
                "amount": "270.00",
                "paid_amount": "270.00",
                "status": "processed",
                "status_detail": "accredited",
                "payment_method": {
                  "id": "pix",
                  "type": "bank_transfer",
                  "e2e_id": "E1234567820250210teste"
                }
              }
            ]
          }
        }
        """;

    // T4.1.1 — criar: referência própria vai como
    // external_reference, valor em reais com ponto,
    // validade no fim do vencimento (G1), chave de
    // idempotência no cabeçalho e token do vendedor.
    [Fact]
    public async Task T411_CriarCobranca_MontaPedidoETraduzResposta()
    {
        var dublê = new ProvedorDuble(
            _ => Resposta(HttpStatusCode.Created, OrdemPendente));
        var provedor = CriarProvedor(dublê);

        var resultado = await provedor.CriarCobrancaAsync(
            Credencial, CobrancaDeTeste());

        resultado.Sucesso.Should().BeTrue();
        var cobranca = resultado.Valor!;
        cobranca.IdProvedor.Should().Be("ORD01TESTE");
        cobranca.Referencia.Should()
            .Be("titulo-42-fatura-00002");
        cobranca.Estado.Should()
            .Be(EstadoCobrancaProvedor.Pendente);
        cobranca.ValorCentavos.Should().Be(27_000);
        cobranca.CopiaECola.Should()
            .Be("00020126copia-e-cola-de-teste");
        cobranca.IdTransacao.Should().Be("PAY01TESTE");

        var pedido = dublê.Pedidos.Should().ContainSingle()
            .Subject;
        pedido.Metodo.Should().Be(HttpMethod.Post);
        pedido.Caminho.Should().Be("v1/orders");
        pedido.Autorizacao.Should().Be("Bearer token-de-teste");
        pedido.ChaveIdempotencia.Should().Be("chave-titulo-42");

        using var corpo = JsonDocument.Parse(pedido.Corpo!);
        var raiz = corpo.RootElement;
        raiz.GetProperty("type").GetString()
            .Should().Be("online");
        raiz.GetProperty("external_reference").GetString()
            .Should().Be("titulo-42-fatura-00002");
        raiz.GetProperty("total_amount").GetString()
            .Should().Be("270.00");
        raiz.GetProperty("payer")
            .GetProperty("email").GetString()
            .Should().Be("cliente@exemplo.com.br");
        var pagamento = raiz.GetProperty("transactions")
            .GetProperty("payments")[0];
        pagamento.GetProperty("payment_method")
            .GetProperty("id").GetString().Should().Be("pix");
        pagamento.GetProperty("date_of_expiration")
            .GetString().Should()
            .Be("2025-02-10T23:59:59.000-03:00");
    }

    // T4.1.1 — consultar: estado pago traduzido, valor
    // pago em centavos e id da transação do Pix.
    [Fact]
    public async Task T411_ConsultarCobrancaPaga_TraduzEstadoEValor()
    {
        var dublê = new ProvedorDuble(
            _ => Resposta(HttpStatusCode.OK, OrdemPaga));
        var provedor = CriarProvedor(dublê);

        var resultado = await provedor.ConsultarCobrancaAsync(
            Credencial, "ORD01TESTE");

        resultado.Sucesso.Should().BeTrue();
        resultado.Valor!.Estado.Should()
            .Be(EstadoCobrancaProvedor.Paga);
        resultado.Valor.ValorPagoCentavos.Should().Be(27_000);
        dublê.Pedidos[0].Caminho.Should()
            .Be("v1/orders/ORD01TESTE");
    }

    // T4.1.1 — erro do provedor traduzido sem derrubar
    // o chamador: credencial recusada não repete a
    // chamada e a mensagem não carrega o token.
    [Fact]
    public async Task T411_CredencialRecusada_ErroTraduzidoSemRepetir()
    {
        var dublê = new ProvedorDuble(
            _ => Resposta(
                HttpStatusCode.Unauthorized,
                """{"message":"invalid access token","error":"unauthorized"}"""));
        var provedor = CriarProvedor(dublê);

        var resultado = await provedor.CriarCobrancaAsync(
            Credencial, CobrancaDeTeste());

        resultado.Sucesso.Should().BeFalse();
        resultado.Erro!.Tipo.Should()
            .Be(TipoErroProvedor.CredencialInvalida);
        resultado.Erro.CodigoHttp.Should().Be(401);
        resultado.Erro.Mensagem.Should()
            .NotContain("token-de-teste");
        dublê.Pedidos.Should().ContainSingle();
    }

    // Falha transitória (5xx) repete uma vez com a
    // mesma chave de idempotência — repetir sem
    // duplicar a cobrança.
    [Fact]
    public async Task FalhaTransitoria_RepeteComMesmaChave()
    {
        var chamadas = 0;
        var dublê = new ProvedorDuble(_ =>
        {
            chamadas++;
            return chamadas == 1
                ? Resposta(
                    HttpStatusCode.InternalServerError, "{}")
                : Resposta(HttpStatusCode.Created, OrdemPendente);
        });
        var provedor = CriarProvedor(dublê);

        var resultado = await provedor.CriarCobrancaAsync(
            Credencial, CobrancaDeTeste());

        resultado.Sucesso.Should().BeTrue();
        dublê.Pedidos.Should().HaveCount(2);
        dublê.Pedidos.Should().OnlyContain(
            p => p.ChaveIdempotencia == "chave-titulo-42");
    }

    // Provedor fora do ar nas duas tentativas: erro
    // traduzido de indisponibilidade, sem exceção.
    [Fact]
    public async Task ProvedorForaDoAr_ErroDeIndisponibilidade()
    {
        var dublê = new ProvedorDuble(
            _ => throw new HttpRequestException("sem rede"));
        var provedor = CriarProvedor(dublê);

        var resultado = await provedor.ConsultarCobrancaAsync(
            Credencial, "ORD01TESTE");

        resultado.Sucesso.Should().BeFalse();
        resultado.Erro!.Tipo.Should()
            .Be(TipoErroProvedor.ProvedorIndisponivel);
        dublê.Pedidos.Should().HaveCount(2);
    }

    // Tempo limite estourado vira erro tipado, não
    // exceção de cancelamento para o chamador.
    [Fact]
    public async Task TempoEsgotado_ErroTipado()
    {
        var dublê = new ProvedorDuble(async (_, token) =>
        {
            await Task.Delay(
                TimeSpan.FromSeconds(10), token);
            return Resposta(HttpStatusCode.OK, OrdemPaga);
        });
        var provedor = CriarProvedor(
            dublê, tempoLimite: TimeSpan.FromMilliseconds(50));

        var resultado = await provedor.ConsultarCobrancaAsync(
            Credencial, "ORD01TESTE");

        resultado.Sucesso.Should().BeFalse();
        resultado.Erro!.Tipo.Should()
            .Be(TipoErroProvedor.TempoEsgotado);
    }

    // Pedido inválido nem sai da plataforma: referência
    // fora do padrão do provedor e validade passada.
    [Fact]
    public async Task PedidoInvalido_NaoChamaOProvedor()
    {
        var dublê = new ProvedorDuble(
            _ => Resposta(HttpStatusCode.Created, OrdemPendente));
        var provedor = CriarProvedor(dublê);

        var referenciaRuim = CobrancaDeTeste() with
        {
            Referencia = "fatura 02/2025 com espaço",
        };
        var resultado = await provedor.CriarCobrancaAsync(
            Credencial, referenciaRuim);

        resultado.Erro!.Tipo.Should()
            .Be(TipoErroProvedor.RequisicaoInvalida);
        dublê.Pedidos.Should().BeEmpty();
    }

    // Cancelar chama o endpoint de cancelamento e
    // traduz o estado cancelado.
    [Fact]
    public async Task CancelarCobranca_ChamaEndpointETraduz()
    {
        var cancelada = OrdemPendente
            .Replace(
                "\"action_required\"", "\"canceled\"",
                StringComparison.Ordinal)
            .Replace(
                "\"waiting_transfer\"", "\"canceled\"",
                StringComparison.Ordinal);
        var dublê = new ProvedorDuble(
            _ => Resposta(HttpStatusCode.OK, cancelada));
        var provedor = CriarProvedor(dublê);

        var resultado = await provedor.CancelarCobrancaAsync(
            Credencial, "ORD01TESTE");

        resultado.Valor!.Estado.Should()
            .Be(EstadoCobrancaProvedor.Cancelada);
        dublê.Pedidos[0].Caminho.Should()
            .Be("v1/orders/ORD01TESTE/cancel");
    }

    // Assinatura do webhook: HMAC-SHA256 do manifesto
    // id/request-id/ts, comparação em tempo constante;
    // segredo ou valor adulterado não valida.
    [Fact]
    public void AssinaturaWebhook_ValidaSoComSegredoCerto()
    {
        var provedor = CriarProvedor(new ProvedorDuble(
            _ => Resposta(HttpStatusCode.OK, "{}")));
        const string manifesto =
            "id:ORD01TESTE;request-id:req-1;ts:1738000000;";
        using var hmac = new HMACSHA256(
            Encoding.UTF8.GetBytes("segredo"));
        var assinatura = Convert.ToHexString(
            hmac.ComputeHash(
                Encoding.UTF8.GetBytes(manifesto)))
            .ToLowerInvariant();
        var cabecalho =
            $"ts=1738000000,v1={assinatura}";

        provedor.ValidarAssinaturaWebhook(
                "segredo", "ORD01TESTE", "req-1", cabecalho)
            .Should().BeTrue();
        provedor.ValidarAssinaturaWebhook(
                "outro-segredo", "ORD01TESTE", "req-1",
                cabecalho)
            .Should().BeFalse();
        provedor.ValidarAssinaturaWebhook(
                "segredo", "ORD01TESTE", "req-1",
                "ts=1738000000,v1=0000")
            .Should().BeFalse();
        provedor.ValidarAssinaturaWebhook(
                "segredo", "ORD01TESTE", "req-1", null)
            .Should().BeFalse();
    }

    // Regressão 30/12/2026: com dois construtores
    // públicos, a fábrica do cliente HTTP tipado não
    // sabia qual usar e a resolução lançava
    // InvalidOperationException (500 em produção em
    // /financeiro/titulos). O registro abaixo replica
    // o de ServiceCollectionExtensions na API.
    [Fact]
    public void ResolucaoPeloContainer_ClienteTipadoNaoLanca()
    {
        var servicos = new ServiceCollection();
        servicos.AddLogging();
        servicos.AddSingleton<IClock>(
            new RelogioFixo(Agora));
        servicos.AddHttpClient<IProvedorPix,
            MercadoPagoProvedorPix>(cliente =>
            {
                cliente.BaseAddress = new Uri(
                    "https://api.mercadopago.com/");
            });
        using var provedor = servicos
            .BuildServiceProvider();

        var pix = provedor
            .GetRequiredService<IProvedorPix>();

        pix.Should().BeOfType<MercadoPagoProvedorPix>();
    }

    private static MercadoPagoProvedorPix CriarProvedor(
        ProvedorDuble dublê,
        TimeSpan? tempoLimite = null)
    {
        var http = new HttpClient(dublê)
        {
            BaseAddress = new Uri("https://api.exemplo/"),
        };
        return new MercadoPagoProvedorPix(
            http,
            new RelogioFixo(Agora),
            NullLogger<MercadoPagoProvedorPix>.Instance,
            tempoLimite ?? TimeSpan.FromSeconds(5),
            TimeSpan.Zero);
    }

    private static HttpResponseMessage Resposta(
        HttpStatusCode codigo, string corpo) => new(codigo)
        {
            Content = new StringContent(
                corpo, Encoding.UTF8, "application/json"),
        };

    private sealed class RelogioFixo(DateTime agora) : IClock
    {
        public DateTime UtcNow => agora;
    }

    private sealed record PedidoCapturado(
        HttpMethod Metodo,
        string Caminho,
        string? Autorizacao,
        string? ChaveIdempotencia,
        string? Corpo);

    private sealed class ProvedorDuble(
        Func<HttpRequestMessage, CancellationToken,
            Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        private readonly List<PedidoCapturado> _pedidos = [];

        public List<PedidoCapturado> Pedidos => _pedidos;

        public ProvedorDuble(
            Func<HttpRequestMessage, HttpResponseMessage>
                responder)
            : this((pedido, _) =>
                Task.FromResult(responder(pedido)))
        {
        }

        protected override async Task<HttpResponseMessage>
            SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
        {
            var corpo = request.Content is null
                ? null
                : await request.Content
                    .ReadAsStringAsync(cancellationToken);
            _pedidos.Add(new PedidoCapturado(
                request.Method,
                request.RequestUri!.AbsolutePath.TrimStart('/'),
                request.Headers.Authorization?.ToString(),
                request.Headers.TryGetValues(
                    "X-Idempotency-Key", out var chaves)
                    ? string.Join(",", chaves)
                    : null,
                corpo));
            return await responder(request, cancellationToken);
        }
    }
}
