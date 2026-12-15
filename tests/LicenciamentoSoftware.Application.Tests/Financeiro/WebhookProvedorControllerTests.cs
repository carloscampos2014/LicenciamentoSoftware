using System.Reflection;
using System.Text;
using FluentAssertions;
using LicenciamentoSoftware.Api.Controllers;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using NSubstitute;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Porta pública do webhook do provedor (Fase 4,
/// tarefa 4.4, decisão G4): único endpoint público
/// novo da fase, autenticado por assinatura no
/// serviço. Aqui prova-se a casca: anônimo com rate
/// limit e teto de corpo, só identificadores lidos
/// do JSON, resposta genérica sem vazar existência.
/// </summary>
public class WebhookProvedorControllerTests
{
    private readonly IWebhookProvedorService _webhook =
        Substitute.For<IWebhookProvedorService>();

    [Fact]
    public void Receber_AnonimoComRateLimitETetoDeCorpo()
    {
        var metodo = typeof(WebhookProvedorController)
            .GetMethod(nameof(WebhookProvedorController.Receber))!;

        metodo.GetCustomAttribute<AllowAnonymousAttribute>()
            .Should().NotBeNull();
        metodo.GetCustomAttribute<EnableRateLimitingAttribute>()!
            .PolicyName.Should().Be("webhook-provedor");
        ((IRequestSizeLimitMetadata)metodo
            .GetCustomAttribute<RequestSizeLimitAttribute>()!)
            .MaxRequestBodySize.Should().Be(16 * 1024);
        // Nenhum [Authorize] na classe: a autenticação
        // é a assinatura, não sessão de usuário.
        typeof(WebhookProvedorController)
            .GetCustomAttribute<AuthorizeAttribute>()
            .Should().BeNull();
    }

    [Fact]
    public void Interpretar_LeSoIdentificadores()
    {
        var texto = WebhookProvedorController.Interpretar(
            """{"id":"evt-1","type":"orders","data":{"id":"ord-9"},"valor":999}""",
            "req-1", "ts=1,v1=abc");
        texto.Should().NotBeNull();
        texto!.Provedor.Should().Be("mercado_pago");
        texto.IdEvento.Should().Be("evt-1");
        texto.IdRecurso.Should().Be("ord-9");
        texto.Tipo.Should().Be("orders");
        texto.IdRequisicao.Should().Be("req-1");
        texto.Assinatura.Should().Be("ts=1,v1=abc");

        // Id numérico também é aceito.
        var numero = WebhookProvedorController.Interpretar(
            """{"id":123,"action":"order.updated","data":{"id":456}}""",
            null, null);
        numero!.IdEvento.Should().Be("123");
        numero.IdRecurso.Should().Be("456");
        numero.Tipo.Should().Be("order.updated");

        WebhookProvedorController.Interpretar(
            "isso não é json", null, null).Should().BeNull();
        WebhookProvedorController.Interpretar(
            "[1,2]", null, null).Should().BeNull();
    }

    [Fact]
    public async Task Receber_RespostasGenericas()
    {
        const string corpo =
            """{"id":"evt-1","type":"orders","data":{"id":"ord-9"}}""";
        var controller = ControllerComCorpo(corpo);

        _webhook.ProcessarAsync(
                Arg.Any<NotificacaoWebhookProvedor>(),
                Arg.Any<CancellationToken>())
            .Returns(new WebhookProvedorResultado(
                ResultadoWebhookProvedor.Rejeitado,
                "assinatura_invalida"));
        var rejeitado = await controller.Receber(
            "mercado-pago", CancellationToken.None);
        rejeitado.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(401);

        _webhook.ProcessarAsync(
                Arg.Any<NotificacaoWebhookProvedor>(),
                Arg.Any<CancellationToken>())
            .Returns(new WebhookProvedorResultado(
                ResultadoWebhookProvedor.Aceito, null));
        controller = ControllerComCorpo(corpo);
        var aceito = await controller.Receber(
            "mercado-pago", CancellationToken.None);
        aceito.Should().BeOfType<OkObjectResult>();

        _webhook.ProcessarAsync(
                Arg.Any<NotificacaoWebhookProvedor>(),
                Arg.Any<CancellationToken>())
            .Returns(new WebhookProvedorResultado(
                ResultadoWebhookProvedor.ConsultaFalhou,
                "consulta_ao_provedor_falhou"));
        controller = ControllerComCorpo(corpo);
        var falhou = await controller.Receber(
            "mercado-pago", CancellationToken.None);
        falhou.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(503);

        // Provedor desconhecido nem chega ao serviço.
        var desconhecido = await controller.Receber(
            "outro-provedor", CancellationToken.None);
        desconhecido.Should().BeOfType<NotFoundResult>();
    }

    [Fact]
    public async Task Receber_CorpoGiganteOuIlegivel_NaoProcessa()
    {
        var gigante = ControllerComCorpo(
            new string('x', 16 * 1024 + 1));
        var resultado = await gigante.Receber(
            "mercado-pago", CancellationToken.None);
        resultado.Should().BeOfType<StatusCodeResult>()
            .Which.StatusCode.Should().Be(413);

        var ilegivel = ControllerComCorpo("não é json");
        var invalido = await ilegivel.Receber(
            "mercado-pago", CancellationToken.None);
        invalido.Should().BeOfType<BadRequestObjectResult>();

        await _webhook.DidNotReceive().ProcessarAsync(
            Arg.Any<NotificacaoWebhookProvedor>(),
            Arg.Any<CancellationToken>());
    }

    private WebhookProvedorController ControllerComCorpo(
        string corpo)
    {
        var bytes = Encoding.UTF8.GetBytes(corpo);
        var contexto = new DefaultHttpContext();
        contexto.Request.Body = new MemoryStream(bytes);
        contexto.Request.ContentLength = bytes.Length;
        contexto.Request.Headers["x-signature"] = "ts=1,v1=abc";
        contexto.Request.Headers["x-request-id"] = "req-1";
        return new WebhookProvedorController(_webhook)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = contexto,
            },
        };
    }
}
