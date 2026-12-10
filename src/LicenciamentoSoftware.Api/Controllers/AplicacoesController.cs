using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Aplicacao.Commands;
using LicenciamentoSoftware.Application.Aplicacao.Handlers;
using LicenciamentoSoftware.Application.Aplicacao.Queries;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LicenciamentoSoftware.Api.Controllers;

[ApiController]
[Route("aplicacoes")]
// Policy da classe é a menos restritiva (Leitor) — ver UsuariosController:
// [Authorize] da classe e da ação se somam (AND). Ações de escrita carregam
// explicitamente "AdministradorCliente" abaixo.
[Authorize(Policy = "Leitor")]
public sealed class AplicacoesController : ControllerBase
{
    private readonly CriarAplicacaoHandler _criarHandler;
    private readonly AtualizarAplicacaoHandler _atualizarHandler;
    private readonly DesativarAplicacaoHandler _desativarHandler;
    private readonly BuscarAplicacaoPorIdHandler _buscarHandler;
    private readonly ListarAplicacoesHandler _listarHandler;
    private readonly ICurrentUser _currentUser;

    public AplicacoesController(
        CriarAplicacaoHandler criarHandler,
        AtualizarAplicacaoHandler atualizarHandler,
        DesativarAplicacaoHandler desativarHandler,
        BuscarAplicacaoPorIdHandler buscarHandler,
        ListarAplicacoesHandler listarHandler,
        ICurrentUser currentUser)
    {
        _criarHandler     = criarHandler;
        _atualizarHandler = atualizarHandler;
        _desativarHandler = desativarHandler;
        _buscarHandler    = buscarHandler;
        _listarHandler    = listarHandler;
        _currentUser      = currentUser;
    }

    [HttpGet]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> Listar(
        [FromQuery] string? titulo,
        [FromQuery] bool? ativo,
        [FromQuery] int pagina = 1,
        [FromQuery] int tamanhoPagina = 20,
        CancellationToken ct = default)
    {
        var resultado = await _listarHandler.HandleAsync(
            new ListarAplicacoesQuery
            {
                IdCliente = _currentUser.IdCliente,
                Titulo = titulo,
                Ativo = ativo,
                Pagina = pagina,
                TamanhoPagina = tamanhoPagina
            }, ct);
        return Ok(resultado);
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> BuscarPorId(Guid id, CancellationToken ct)
    {
        var resultado = await _buscarHandler.HandleAsync(id, ct);
        return resultado is null ? NotFound() : Ok(resultado);
    }

    [HttpPost]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> Criar([FromBody] CriarAplicacaoRequest request, CancellationToken ct)
    {
        // IdCliente sempre do JWT — nunca do body
        var resultado = await _criarHandler.HandleAsync(
            new CriarAplicacaoCommand(
                _currentUser.IdCliente,
                request.Titulo,
                request.IdTipoLicenca,
                request.Descricao), ct);

        return resultado switch
        {
            CriarAplicacaoResult.Sucesso s                => CreatedAtAction(nameof(BuscarPorId), new { id = s.Aplicacao.Id }, s.Aplicacao),
            CriarAplicacaoResult.Invalido i               => UnprocessableEntity(new { Erros = i.Erros }),
            CriarAplicacaoResult.TipoLicencaNaoEncontrado => UnprocessableEntity(new { Erro = "Tipo de licença não encontrado." }),
            _                                             => Problem("Ocorreu um erro inesperado. Tente novamente mais tarde.", statusCode: 500, title: "Erro interno do servidor"),
        };
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> Atualizar(Guid id, [FromBody] AtualizarAplicacaoRequest request, CancellationToken ct)
    {
        var resultado = await _atualizarHandler.HandleAsync(
            new AtualizarAplicacaoCommand(id, request.Titulo, request.Descricao), ct);

        return resultado switch
        {
            AtualizarAplicacaoResult.Sucesso s     => Ok(s.Aplicacao),
            AtualizarAplicacaoResult.Invalido i    => UnprocessableEntity(new { Erros = i.Erros }),
            AtualizarAplicacaoResult.NaoEncontrado => NotFound(),
            _                                      => Problem("Ocorreu um erro inesperado. Tente novamente mais tarde.", statusCode: 500, title: "Erro interno do servidor"),
        };
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = "AdministradorCliente")]
    public async Task<IActionResult> Desativar(Guid id, CancellationToken ct)
    {
        var resultado = await _desativarHandler.HandleAsync(id, ct);

        return resultado switch
        {
            DesativarAplicacaoResult.Sucesso       => NoContent(),
            DesativarAplicacaoResult.NaoEncontrado => NotFound(),
            DesativarAplicacaoResult.JaInativo     => Conflict(new { Erro = "Aplicação já está inativa." }),
            _                                      => Problem("Ocorreu um erro inesperado. Tente novamente mais tarde.", statusCode: 500, title: "Erro interno do servidor"),
        };
    }
}

public sealed record CriarAplicacaoRequest(string Titulo, Guid IdTipoLicenca, string? Descricao);
public sealed record AtualizarAplicacaoRequest(string Titulo, string? Descricao);
