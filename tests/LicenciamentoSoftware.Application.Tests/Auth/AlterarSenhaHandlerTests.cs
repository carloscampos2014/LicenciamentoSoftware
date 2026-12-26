using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Auth.Handlers;
using NSubstitute;
using DomainUsuario = LicenciamentoSoftware.Domain.Entities.Usuario;
using Xunit;

namespace LicenciamentoSoftware.Application.Tests.Auth;

public class AlterarSenhaHandlerTests
{
    private readonly IUsuarioRepository _usuarioRepo = Substitute.For<IUsuarioRepository>();
    private readonly IPasswordHasher _hasher = Substitute.For<IPasswordHasher>();
    private readonly IRecuperacaoSenhaRepository _recuperacaoRepo = Substitute.For<IRecuperacaoSenhaRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly AlterarSenhaHandler _handler;

    public AlterarSenhaHandlerTests()
    {
        _handler = new AlterarSenhaHandler(_usuarioRepo, _hasher, _recuperacaoRepo, _uow);
    }

    [Fact]
    public async Task HandleAsync_SenhaCorreta_RetornaSucesso()
    {
        var usuario = DomainUsuario.Criar(Guid.NewGuid(), "Carlos", "$2a$12$hash", "carlos@email.com");
        _usuarioRepo.BuscarPorIdAsync(usuario.Id, default).Returns(usuario);
        _hasher.Verificar("senhaAtual", usuario.SenhaHash).Returns(true);
        _hasher.Hash("NovaSenha1!").Returns("$2a$12$novo");

        var cmd = new AlterarSenhaCommand(usuario.Id, "senhaAtual", "NovaSenha1!", "NovaSenha1!");
        var result = await _handler.HandleAsync(cmd);

        result.Should().BeOfType<AlterarSenhaResult.Sucesso>();
        await _usuarioRepo.Received(1).DefinirSenhaAsync(usuario.Id, "$2a$12$novo", default);
        await _usuarioRepo.Received(1).RevogarTodosRefreshTokensAsync(usuario.Id, default);
        // Links de recuperação pendentes não sobrevivem à troca de senha.
        await _recuperacaoRepo.Received(1).InvalidarPendentesAsync(usuario.Id, default);
    }

    [Fact]
    public async Task HandleAsync_SenhaAtualIncorreta_RetornaSenhaAtualIncorreta()
    {
        var usuario = DomainUsuario.Criar(Guid.NewGuid(), "Carlos", "$2a$12$hash", "carlos@email.com");
        _usuarioRepo.BuscarPorIdAsync(usuario.Id, default).Returns(usuario);
        _hasher.Verificar("errada", usuario.SenhaHash).Returns(false);

        var cmd = new AlterarSenhaCommand(usuario.Id, "errada", "NovaSenha1!", "NovaSenha1!");
        var result = await _handler.HandleAsync(cmd);

        result.Should().BeOfType<AlterarSenhaResult.SenhaAtualIncorreta>();
        await _usuarioRepo.DidNotReceive()
            .DefinirSenhaAsync(Arg.Any<Guid>(), Arg.Any<string>(), default);
    }

    [Fact]
    public async Task HandleAsync_ConfirmacaoNaoConfere_RetornaInvalido()
    {
        var cmd = new AlterarSenhaCommand(Guid.NewGuid(), "senhaAtual", "NovaSenha1!", "diferente");
        var result = await _handler.HandleAsync(cmd);

        result.Should().BeOfType<AlterarSenhaResult.Invalido>()
            .Which.Erros.Should().ContainSingle(e => e.Contains("confirmação"));
    }

    [Fact]
    public async Task HandleAsync_NovaSenhaCurta_RetornaInvalido()
    {
        var cmd = new AlterarSenhaCommand(Guid.NewGuid(), "senhaAtual", "1234567", "1234567");
        var result = await _handler.HandleAsync(cmd);

        result.Should().BeOfType<AlterarSenhaResult.Invalido>()
            .Which.Erros.Should().ContainSingle(e => e.Contains("8 caracteres"));
    }

    [Fact]
    public async Task HandleAsync_NovaSenhaLongaMasFraca_RetornaInvalido()
    {
        // 12 caracteres mas sem maiúscula nem especial — a regra de senha forte
        // (achado 9) exige maiúscula, número e caractere especial.
        var cmd = new AlterarSenhaCommand(Guid.NewGuid(), "senhaAtual", "novasenha123", "novasenha123");
        var result = await _handler.HandleAsync(cmd);

        result.Should().BeOfType<AlterarSenhaResult.Invalido>()
            .Which.Erros.Should().ContainSingle(e => e.Contains("maiúscula"));
    }

    [Fact]
    public async Task HandleAsync_UsuarioNaoEncontrado_RetornaUsuarioNaoEncontrado()
    {
        var id = Guid.NewGuid();
        _usuarioRepo.BuscarPorIdAsync(id, default).Returns((DomainUsuario?)null);

        var cmd = new AlterarSenhaCommand(id, "senhaAtual", "NovaSenha1!", "NovaSenha1!");
        var result = await _handler.HandleAsync(cmd);

        result.Should().BeOfType<AlterarSenhaResult.UsuarioNaoEncontrado>();
    }
}
