using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Auth.Handlers;
using NSubstitute;
using DomainUsuario = LicenciamentoSoftware.Domain.Entities.Usuario;
using Xunit;

namespace LicenciamentoSoftware.Application.Tests.Auth;

public class EsqueciSenhaHandlerTests
{
    private readonly IUsuarioRepository _usuarioRepo = Substitute.For<IUsuarioRepository>();
    private readonly IRecuperacaoSenhaRepository _recuperacaoRepo = Substitute.For<IRecuperacaoSenhaRepository>();
    private readonly IEmailService _email = Substitute.For<IEmailService>();
    private readonly IEmailTemplateRenderer _renderer = Substitute.For<IEmailTemplateRenderer>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly EsqueciSenhaHandler _handler;

    private static readonly DateTime Agora = new(2026, 8, 8, 12, 0, 0, DateTimeKind.Utc);

    public EsqueciSenhaHandlerTests()
    {
        _clock.UtcNow.Returns(Agora);
        _renderer.Renderizar(Arg.Any<string>(), Arg.Any<Dictionary<string, string>>())
            .Returns("<html>link</html>");

        _handler = new EsqueciSenhaHandler(
            _usuarioRepo, _recuperacaoRepo, _email, _renderer,
            _clock, _uow, "https://licensemanager.enzojb.com.br");
    }

    [Fact]
    public async Task HandleAsync_EmailExistente_EnviaEmailESalvaToken()
    {
        var usuario = DomainUsuario.Criar(Guid.NewGuid(), "Carlos", "$2a$12$hash", "carlos@email.com");
        _usuarioRepo.BuscarPorEmailAsync("carlos@email.com", default).Returns(usuario);

        await _handler.HandleAsync("carlos@email.com");

        await _recuperacaoRepo.Received(1)
            .SalvarAsync(usuario.Id, Arg.Any<string>(), Arg.Any<DateTime>(), default);
        await _email.Received(1)
            .EnviarAsync("carlos@email.com", Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_EmailNaoExistente_NaoEnviaEmailNemSalvaToken()
    {
        _usuarioRepo.BuscarPorEmailAsync("nao@existe.com", default).Returns((DomainUsuario?)null);

        await _handler.Invoking(h => h.HandleAsync("nao@existe.com"))
            .Should().NotThrowAsync();

        await _recuperacaoRepo.DidNotReceive()
            .SalvarAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(), default);
        await _email.DidNotReceive()
            .EnviarAsync(Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_NovoPedido_InvalidaLinksPendentesAnteriores()
    {
        var usuario = DomainUsuario.Criar(Guid.NewGuid(), "Carlos", "$2a$12$hash", "carlos@email.com");
        _usuarioRepo.BuscarPorEmailAsync("carlos@email.com", default).Returns(usuario);
        // Último pedido fora do cooldown de 2 minutos.
        _recuperacaoRepo.ObterUltimoPedidoAsync(usuario.Id, default)
            .Returns(Agora.AddMinutes(-10));

        await _handler.HandleAsync("carlos@email.com");

        await _recuperacaoRepo.Received(1).InvalidarPendentesAsync(usuario.Id, default);
        await _recuperacaoRepo.Received(1)
            .SalvarAsync(usuario.Id, Arg.Any<string>(), Arg.Any<DateTime>(), default);
        await _email.Received(1)
            .EnviarAsync("carlos@email.com", Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_PedidoDentroDoCooldown_NaoGeraTokenNemEnviaEmail()
    {
        var usuario = DomainUsuario.Criar(Guid.NewGuid(), "Carlos", "$2a$12$hash", "carlos@email.com");
        _usuarioRepo.BuscarPorEmailAsync("carlos@email.com", default).Returns(usuario);
        // Pedido há 1 minuto: dentro do cooldown de 2 minutos, o link
        // anterior segue válido e nada novo é gerado/enviado.
        _recuperacaoRepo.ObterUltimoPedidoAsync(usuario.Id, default)
            .Returns(Agora.AddMinutes(-1));

        await _handler.Invoking(h => h.HandleAsync("carlos@email.com"))
            .Should().NotThrowAsync();

        await _recuperacaoRepo.DidNotReceive().InvalidarPendentesAsync(Arg.Any<Guid>(), default);
        await _recuperacaoRepo.DidNotReceive()
            .SalvarAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(), default);
        await _email.DidNotReceive()
            .EnviarAsync(Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandleAsync_NomeComHtml_EnviaNomeCodificadoParaTemplate()
    {
        var usuario = DomainUsuario.Criar(
            Guid.NewGuid(), "<a href=\"https://exemplo.invalid\">Carlos</a>",
            "$2a$12$hash", "carlos@email.com");
        _usuarioRepo.BuscarPorEmailAsync("carlos@email.com", default).Returns(usuario);

        string? nomeCapturado = null;
        _renderer.Renderizar(Arg.Any<string>(),
                Arg.Do<Dictionary<string, string>>(d => nomeCapturado = d["NomeUsuario"]))
            .Returns("<html>link</html>");

        await _handler.HandleAsync("carlos@email.com");

        nomeCapturado.Should().Be(
            "&lt;a href=&quot;https://exemplo.invalid&quot;&gt;Carlos&lt;/a&gt;");
    }

    [Fact]
    public async Task HandleAsync_TokenExpiracaoEm1Hora()
    {
        var usuario = DomainUsuario.Criar(Guid.NewGuid(), "Carlos", "$2a$12$hash", "carlos@email.com");
        _usuarioRepo.BuscarPorEmailAsync("carlos@email.com", default).Returns(usuario);

        await _handler.HandleAsync("carlos@email.com");

        var esperado = Agora.AddHours(1);
        await _recuperacaoRepo.Received(1)
            .SalvarAsync(usuario.Id, Arg.Any<string>(),
                Arg.Is<DateTime>(d => d == esperado), default);
    }
}
