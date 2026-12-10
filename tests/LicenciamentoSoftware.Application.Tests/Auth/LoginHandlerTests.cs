using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Auth.Commands;
using LicenciamentoSoftware.Application.Auth.Handlers;
using LicenciamentoSoftware.Application.Auth.Results;
using LicenciamentoSoftware.Application.Cliente.Abstractions;
using LicenciamentoSoftware.Application.Cliente.Results;
using NSubstitute;
using System.Security.Cryptography;
using System.Text;
using DomainUsuario = LicenciamentoSoftware.Domain.Entities.Usuario;

namespace LicenciamentoSoftware.Application.Tests.Auth;

public class LoginHandlerTests
{
    private readonly IUsuarioRepository _usuarioRepo = Substitute.For<IUsuarioRepository>();
    private readonly IPasswordHasher _hasher = Substitute.For<IPasswordHasher>();
    private readonly IJwtTokenService _jwt = Substitute.For<IJwtTokenService>();
    private readonly IRefreshTokenRepository _refreshRepo = Substitute.For<IRefreshTokenRepository>();
    private readonly IClienteRepository _clienteRepo = Substitute.For<IClienteRepository>();
    private readonly IClock _clock = Substitute.For<IClock>();

    private LoginHandler CriarHandler() =>
        new(_usuarioRepo, _hasher, _jwt, _refreshRepo, _clienteRepo, _clock);

    private static DomainUsuario CriarUsuario(bool comTotp = false)
    {
        var u = DomainUsuario.Criar(Guid.NewGuid(), "Teste", "hash_bcrypt");
        if (comTotp) u.DefinirTotpSecret("SEGREDO_TOTP_BASE32");
        return u;
    }

    /// <summary>Configura o ClienteRepository para retornar um cliente ativo (padrão nos testes).</summary>
    private void ConfigurarClienteAtivo()
    {
        var clienteResult = new ClienteResult(
            Guid.NewGuid(), "Empresa Teste", 2, "00000000000000",
            "empresa@teste.com", null, Ativo: true);
        _clienteRepo.BuscarPorIdAsync(Arg.Any<Guid>()).Returns(clienteResult);
    }

    [Fact]
    public async Task Login_UsuarioNaoEncontrado_RetornaNegado()
    {
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns((DomainUsuario?)null);

        var resultado = await CriarHandler().HandleAsync(
            new LoginCommand("teste@email.com", "senha123"));

        resultado.Should().BeOfType<AuthResult.Negado>();
    }

    [Fact]
    public async Task Login_UsuarioInativo_RetornaNegado()
    {
        var usuario = CriarUsuario();
        usuario.Desativar();
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns(usuario);

        var resultado = await CriarHandler().HandleAsync(
            new LoginCommand("teste@email.com", "senha123"));

        resultado.Should().BeOfType<AuthResult.Negado>();
    }

    [Fact]
    public async Task Login_SenhaErrada_RetornaNegado()
    {
        var usuario = CriarUsuario();
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns(usuario);
        _hasher.Verificar(Arg.Any<string>(), Arg.Any<string>()).Returns(false);

        var resultado = await CriarHandler().HandleAsync(
            new LoginCommand("teste@email.com", "senha_errada"));

        resultado.Should().BeOfType<AuthResult.Negado>();
    }

    [Fact]
    public async Task Login_SemTotp_SenhaCorreta_RetornaSucesso()
    {
        var usuario = CriarUsuario();
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns(usuario);
        _hasher.Verificar(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        _usuarioRepo.BuscarPapelAsync(Arg.Any<Guid>()).Returns("AdministradorCliente");
        _clock.UtcNow.Returns(DateTime.UtcNow);
        ConfigurarClienteAtivo();

        var tokenPar = new TokenPar("access", "refresh", DateTime.UtcNow.AddHours(1));
        _jwt.GerarTokenPar(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>())
            .Returns(tokenPar);

        var resultado = await CriarHandler().HandleAsync(
            new LoginCommand("teste@email.com", "senha_correta"));

        resultado.Should().BeOfType<AuthResult.Sucesso>();
        var sucesso = (AuthResult.Sucesso)resultado;
        sucesso.AccessToken.Should().Be("access");

        // Achado 1: o refresh token é persistido como SHA-256 (hex), não em claro.
        var hashEsperado = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes("refresh"))).ToLowerInvariant();
        await _refreshRepo.Received(1).SalvarAsync(
            Arg.Any<Guid>(), hashEsperado, Arg.Any<DateTime>(), default);
    }

    [Fact]
    public async Task Login_ComTotp_SenhaCorreta_RetornaRequer2FA()
    {
        var usuario = CriarUsuario(comTotp: true);
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns(usuario);
        _hasher.Verificar(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        ConfigurarClienteAtivo();

        var tokenPar = new TokenPar("token_temporario", "refresh", DateTime.UtcNow.AddMinutes(5));
        _jwt.GerarTokenTemporario(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<string?>())
            .Returns(tokenPar);

        var resultado = await CriarHandler().HandleAsync(
            new LoginCommand("teste@email.com", "senha_correta"));

        resultado.Should().BeOfType<AuthResult.Requer2FA>();
        var desafio = (AuthResult.Requer2FA)resultado;
        desafio.TokenTemporario.Should().Be("token_temporario");
    }

    [Fact]
    public async Task Login_ComTotp_EmiteTokenTemporarioDe5Minutos()
    {
        var usuario = CriarUsuario(comTotp: true);
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns(usuario);
        _hasher.Verificar(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        ConfigurarClienteAtivo();

        var tokenPar = new TokenPar("token_temporario", "refresh", DateTime.UtcNow.AddMinutes(5));
        _jwt.GerarTokenTemporario(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<string?>())
            .Returns(tokenPar);

        var resultado = await CriarHandler().HandleAsync(
            new LoginCommand("teste@email.com", "senha_correta"));

        resultado.Should().BeOfType<AuthResult.Requer2FA>();

        // Achado 3: o desafio 2FA é um token temporário de 5 min, não um JWT de 60 min.
        _jwt.Received(1).GerarTokenTemporario(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), "Desafio2FA",
            TimeSpan.FromMinutes(5), Arg.Any<string?>());
    }

    [Fact]
    public async Task Login_ClienteInativo_RetornaNegado()
    {
        var usuario = CriarUsuario();
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns(usuario);
        _hasher.Verificar(Arg.Any<string>(), Arg.Any<string>()).Returns(true);

        var clienteInativo = new ClienteResult(
            Guid.NewGuid(), "Empresa Encerrada", 2, "00000000000000",
            "empresa@teste.com", null, Ativo: false);
        _clienteRepo.BuscarPorIdAsync(Arg.Any<Guid>()).Returns(clienteInativo);

        var resultado = await CriarHandler().HandleAsync(
            new LoginCommand("teste@email.com", "senha_correta"));

        resultado.Should().BeOfType<AuthResult.Negado>();
    }

    [Fact]
    public async Task Login_CincoFalhasSeguidas_BloqueiaContaTemporariamente()
    {
        var usuario = CriarUsuario();
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns(usuario);
        _hasher.Verificar(Arg.Any<string>(), Arg.Any<string>()).Returns(false);
        _clock.UtcNow.Returns(DateTime.UtcNow);
        ConfigurarClienteAtivo();

        // Mesmo handler (mesmo tracker em memória) nas 6 tentativas.
        var handler = CriarHandler();
        for (var i = 0; i < 5; i++)
        {
            var tentativa = await handler.HandleAsync(
                new LoginCommand("teste@email.com", "senha_errada"));
            tentativa.Should().BeOfType<AuthResult.Negado>();
        }

        var bloqueado = await handler.HandleAsync(
            new LoginCommand("teste@email.com", "senha_errada"));

        bloqueado.Should().BeOfType<AuthResult.BloqueadoTemporariamente>();
        ((AuthResult.BloqueadoTemporariamente)bloqueado).RetryAfter
            .Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task Login_SucessoAposFalhas_LimpaContadorDeBloqueio()
    {
        var usuario = CriarUsuario();
        _usuarioRepo.BuscarPorEmailAsync(Arg.Any<string>()).Returns(usuario);
        // 4 falhas, 1 sucesso, 1 falha — se o sucesso não limpasse o contador,
        // a 6ª tentativa cairia no bloqueio (5ª falha).
        _hasher.Verificar(Arg.Any<string>(), Arg.Any<string>())
            .Returns(false, false, false, false, true, false);
        _usuarioRepo.BuscarPapelAsync(Arg.Any<Guid>()).Returns("Leitor");
        _clock.UtcNow.Returns(DateTime.UtcNow);
        ConfigurarClienteAtivo();

        var tokenPar = new TokenPar("access", "refresh", DateTime.UtcNow.AddHours(1));
        _jwt.GerarTokenPar(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>())
            .Returns(tokenPar);

        var handler = CriarHandler();
        for (var i = 0; i < 4; i++)
            (await handler.HandleAsync(new LoginCommand("teste@email.com", "senha_errada")))
                .Should().BeOfType<AuthResult.Negado>();

        (await handler.HandleAsync(new LoginCommand("teste@email.com", "senha_correta")))
            .Should().BeOfType<AuthResult.Sucesso>();

        (await handler.HandleAsync(new LoginCommand("teste@email.com", "senha_errada")))
            .Should().BeOfType<AuthResult.Negado>();
    }
}
