using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Auth.Commands;
using LicenciamentoSoftware.Application.Auth.Handlers;
using LicenciamentoSoftware.Application.Auth.Results;
using NSubstitute;
using System.Security.Claims;
using DomainUsuario = LicenciamentoSoftware.Domain.Entities.Usuario;

namespace LicenciamentoSoftware.Application.Tests.Auth;

public class VerificarTotpHandlerTests
{
    private readonly IUsuarioRepository _usuarioRepo = Substitute.For<IUsuarioRepository>();
    private readonly ITotpService _totp = Substitute.For<ITotpService>();
    private readonly IJwtTokenService _jwt = Substitute.For<IJwtTokenService>();
    private readonly IRefreshTokenRepository _refreshRepo = Substitute.For<IRefreshTokenRepository>();
    private readonly IProtetorSegredoTotp _protetor = Substitute.For<IProtetorSegredoTotp>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IClock _clock = Substitute.For<IClock>();

    private VerificarTotpHandler CriarHandler() =>
        new(_usuarioRepo, _totp, _jwt, _refreshRepo, _protetor, _uow, _clock);

    /// <summary>Principal de um token temporário de desafio 2FA válido.</summary>
    private static ClaimsPrincipal PrincipalDesafio(Guid idUsuario, string papel = "Desafio2FA") =>
        new(new ClaimsIdentity(new[]
        {
            new Claim("sub", idUsuario.ToString()),
            new Claim(ClaimTypes.Role, papel),
        }));

    private DomainUsuario ConfigurarCenarioValido(Guid idUsuario, string segredoArmazenado = "SEGREDO")
    {
        _jwt.ValidarToken(Arg.Any<string>()).Returns(PrincipalDesafio(idUsuario));

        var usuario = DomainUsuario.Criar(idUsuario, "Teste", "hash");
        usuario.DefinirTotpSecret(segredoArmazenado);
        _usuarioRepo.BuscarPorIdAsync(idUsuario).Returns(usuario);
        _protetor.Desproteger(segredoArmazenado).Returns((segredoArmazenado, false));
        _totp.Validar(Arg.Any<string>(), Arg.Any<string>()).Returns(true);
        _usuarioRepo.RegistrarCodigoTotpUsadoAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _usuarioRepo.BuscarPapelAsync(idUsuario).Returns("OperadorCliente");
        _clock.UtcNow.Returns(DateTime.UtcNow);

        var tokenPar = new TokenPar("access_completo", "refresh", DateTime.UtcNow.AddHours(1));
        _jwt.GerarTokenPar(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>())
            .Returns(tokenPar);

        return usuario;
    }

    [Fact]
    public async Task VerificarTotp_TokenDesafioInvalido_RetornaTotpInvalido()
    {
        _jwt.ValidarToken(Arg.Any<string>()).Returns((ClaimsPrincipal?)null);

        var resultado = await CriarHandler().HandleAsync(
            new VerificarTotpCommand("token_invalido", "123456"));

        resultado.Should().BeOfType<AuthResult.TotpInvalido>();
    }

    [Fact]
    public async Task VerificarTotp_TokenDeSessaoCompleta_RetornaTotpInvalido()
    {
        // Achado 3: um JWT de sessão completa não pode ser usado como desafio.
        var idUsuario = Guid.NewGuid();
        _jwt.ValidarToken(Arg.Any<string>()).Returns(PrincipalDesafio(idUsuario, "OperadorCliente"));

        var resultado = await CriarHandler().HandleAsync(
            new VerificarTotpCommand("token_de_sessao", "123456"));

        resultado.Should().BeOfType<AuthResult.TotpInvalido>();
        _totp.DidNotReceive().Validar(Arg.Any<string>(), Arg.Any<string>());
    }

    [Fact]
    public async Task VerificarTotp_CodigoTotpInvalido_RetornaTotpInvalido()
    {
        var idUsuario = Guid.NewGuid();
        ConfigurarCenarioValido(idUsuario);
        _totp.Validar(Arg.Any<string>(), Arg.Any<string>()).Returns(false);

        var resultado = await CriarHandler().HandleAsync(
            new VerificarTotpCommand("token_valido", "000000"));

        resultado.Should().BeOfType<AuthResult.TotpInvalido>();
    }

    [Fact]
    public async Task VerificarTotp_CodigoValido_RetornaSucesso()
    {
        var idUsuario = Guid.NewGuid();
        ConfigurarCenarioValido(idUsuario);

        var resultado = await CriarHandler().HandleAsync(
            new VerificarTotpCommand("token_valido", "123456"));

        resultado.Should().BeOfType<AuthResult.Sucesso>();
        var sucesso = (AuthResult.Sucesso)resultado;
        sucesso.AccessToken.Should().Be("access_completo");
    }

    [Fact]
    public async Task VerificarTotp_CodigoReutilizado_RetornaTotpInvalido()
    {
        // Achado 10: o mesmo código não pode ser usado duas vezes.
        var idUsuario = Guid.NewGuid();
        ConfigurarCenarioValido(idUsuario);
        _usuarioRepo.RegistrarCodigoTotpUsadoAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var resultado = await CriarHandler().HandleAsync(
            new VerificarTotpCommand("token_valido", "123456"));

        resultado.Should().BeOfType<AuthResult.TotpInvalido>();
        await _refreshRepo.DidNotReceive().SalvarAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task VerificarTotp_CincoCodigosInvalidos_BloqueiaUsuarioTemporariamente()
    {
        // Achado 6: lockout progressivo por usuário contra brute force do TOTP.
        var idUsuario = Guid.NewGuid();
        ConfigurarCenarioValido(idUsuario);
        _totp.Validar(Arg.Any<string>(), Arg.Any<string>()).Returns(false);

        // Mesmo handler (mesmo tracker em memória) nas 6 tentativas.
        var handler = CriarHandler();
        for (var i = 0; i < 5; i++)
        {
            var tentativa = await handler.HandleAsync(
                new VerificarTotpCommand("token_valido", "000000"));
            tentativa.Should().BeOfType<AuthResult.TotpInvalido>();
        }

        var bloqueado = await handler.HandleAsync(
            new VerificarTotpCommand("token_valido", "000000"));

        bloqueado.Should().BeOfType<AuthResult.BloqueadoTemporariamente>();
        ((AuthResult.BloqueadoTemporariamente)bloqueado).RetryAfter
            .Should().Be(TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task VerificarTotp_SegredoLegado_FazWriteBackProtegido()
    {
        // Achado 2: segredo legado em texto claro é aceito e reescrito cifrado.
        var idUsuario = Guid.NewGuid();
        var usuario = ConfigurarCenarioValido(idUsuario);
        _protetor.Desproteger("SEGREDO").Returns(("SEGREDO", true));
        _protetor.Proteger("SEGREDO").Returns("SEGREDO_PROTEGIDO");

        var resultado = await CriarHandler().HandleAsync(
            new VerificarTotpCommand("token_valido", "123456"));

        resultado.Should().BeOfType<AuthResult.Sucesso>();
        await _usuarioRepo.Received(1).AtualizarTotpSecretAsync(
            usuario.Id, "SEGREDO_PROTEGIDO", Arg.Any<CancellationToken>());
    }
}
