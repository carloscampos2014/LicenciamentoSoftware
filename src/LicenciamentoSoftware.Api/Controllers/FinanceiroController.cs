using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Queries;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace LicenciamentoSoftware.Api.Controllers;

/// <summary>
/// Módulo financeiro do vendedor (Fase 1, tarefas 1.1/1.2/1.3).
/// Todos os endpoints atrás da flag por vendedor: flag desligada,
/// o módulo responde como indisponível (404), sem vazar dado
/// financeiro (decisão D7). Papéis: Leitor consulta, OperadorCliente
/// cadastra contrato e gera título. IdCliente/IdUsuario sempre do JWT.
/// </summary>
[ApiController]
[Route("financeiro")]
// Policy da classe é a menos restritiva (Leitor) — ver UsuariosController:
// [Authorize] da classe e da ação se somam (AND). A escrita carrega
// explicitamente "OperadorCliente" abaixo.
[Authorize(Policy = "Leitor")]
public sealed class FinanceiroController : ControllerBase
{
    private readonly ObterStatusFinanceiroHandler _statusHandler;
    private readonly ListarLicencasDisponiveisHandler _licencasHandler;
    private readonly ListarContratosHandler _listarHandler;
    private readonly CriarContratoHandler _criarHandler;
    private readonly BuscarContratoPorIdHandler _buscarHandler;
    private readonly ListarTrilhaContratoHandler _trilhaHandler;
    private readonly GerarProximoTituloHandler _gerarTituloHandler;
    private readonly ListarTitulosHandler _listarTitulosHandler;
    private readonly ListarTitulosContratoHandler _titulosContratoHandler;
    private readonly ICurrentUser _currentUser;

    public FinanceiroController(
        ObterStatusFinanceiroHandler statusHandler,
        ListarLicencasDisponiveisHandler licencasHandler,
        ListarContratosHandler listarHandler,
        CriarContratoHandler criarHandler,
        BuscarContratoPorIdHandler buscarHandler,
        ListarTrilhaContratoHandler trilhaHandler,
        GerarProximoTituloHandler gerarTituloHandler,
        ListarTitulosHandler listarTitulosHandler,
        ListarTitulosContratoHandler titulosContratoHandler,
        ICurrentUser currentUser)
    {
        _statusHandler  = statusHandler;
        _licencasHandler = licencasHandler;
        _listarHandler  = listarHandler;
        _criarHandler   = criarHandler;
        _buscarHandler  = buscarHandler;
        _trilhaHandler  = trilhaHandler;
        _gerarTituloHandler = gerarTituloHandler;
        _listarTitulosHandler = listarTitulosHandler;
        _titulosContratoHandler = titulosContratoHandler;
        _currentUser    = currentUser;
    }

    /// <summary>Flag do módulo + sugestões de régua para o cadastro.</summary>
    [HttpGet("status")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        var resultado = await _statusHandler.HandleAsync(_currentUser.IdCliente, ct);
        return Ok(resultado);
    }

    /// <summary>Licenças do vendedor ainda sem contrato (decisão D1).</summary>
    [HttpGet("licencas-disponiveis")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> LicencasDisponiveis(CancellationToken ct)
    {
        var resultado = await _licencasHandler.HandleAsync(_currentUser.IdCliente, ct);
        return resultado switch
        {
            ListarLicencasDisponiveisResult.Sucesso s => Ok(s.Itens),
            _ => NotFound(),
        };
    }

    [HttpGet("contratos")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ListarContratos(
        [FromQuery] string? status,
        [FromQuery] string? clienteFinal,
        [FromQuery] string? periodicidade,
        [FromQuery] int pagina = 1,
        [FromQuery] int tamanhoPagina = 20,
        CancellationToken ct = default)
    {
        var resultado = await _listarHandler.HandleAsync(
            new ListarContratosQuery
            {
                IdCliente = _currentUser.IdCliente,
                Status = status,
                ClienteFinal = clienteFinal,
                Periodicidade = periodicidade,
                Pagina = pagina,
                TamanhoPagina = tamanhoPagina,
            }, ct);
        return resultado switch
        {
            ListarContratosResult.Sucesso s => Ok(s.Pagina),
            _ => NotFound(),
        };
    }

    [HttpPost("contratos")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> CriarContrato(
        [FromBody] CriarContratoRequest request, CancellationToken ct)
    {
        // IdCliente/IdUsuario sempre do JWT — nunca do body. O valor
        // total também não vem do body: é calculado no servidor (D4).
        var resultado = await _criarHandler.HandleAsync(
            new CriarContratoCommand(
                _currentUser.IdCliente,
                _currentUser.Id,
                request.LicencaId,
                request.Tipo,
                request.Periodicidade,
                request.DataInicio,
                request.DiaVencimento,
                request.PeriodoTesteDias,
                request.TipoContagem,
                request.QuantidadeContratada,
                request.PrecoUnitarioCentavos,
                request.DescontoPercentual,
                request.NumeroParcelas,
                request.ReferenciaFiscal,
                request.GerarPrimeiroTituloAutomatico,
                request.PoliticaPosQuitacao,
                request.RegraAmpliacao,
                request.RegraTransferencia,
                request.PoliticaDevolucao,
                request.Regua is null
                    ? null
                    : new ReguaEscolha(
                        request.Regua.DiasCarencia,
                        request.Regua.DiasAteRestrito,
                        request.Regua.DiasAteSuspensao,
                        request.Regua.PrazoXDias)), ct);

        return resultado switch
        {
            CriarContratoResult.Sucesso s => CreatedAtAction(
                nameof(BuscarContrato), new { id = s.Contrato.Id }, s.Contrato),
            CriarContratoResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            CriarContratoResult.LicencaJaVinculada =>
                Conflict(new { Erro = "Licença já possui contrato vinculado. Um contrato por licença, para sempre." }),
            CriarContratoResult.LicencaNaoEncontrada => NotFound(),
            _ => NotFound(), // ModuloInativo: indisponível, sem vazar dado
        };
    }

    [HttpGet("contratos/{id:guid}")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> BuscarContrato(Guid id, CancellationToken ct)
    {
        var resultado = await _buscarHandler.HandleAsync(
            _currentUser.IdCliente, id, ct);
        return resultado switch
        {
            BuscarContratoResult.Sucesso s => Ok(s.Contrato),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Gera o próximo título do contrato (decisão D3): um período
    /// por vez, vencimento escolhido pelo vendedor no corpo
    /// (nulo = sugestão do sistema).
    /// </summary>
    [HttpPost("contratos/{id:guid}/titulos/gerar-proximo")]
    [Authorize(Policy = "OperadorCliente")]
    public async Task<IActionResult> GerarProximoTitulo(
        Guid id, [FromBody] GerarProximoTituloRequest? request,
        CancellationToken ct)
    {
        var resultado = await _gerarTituloHandler.HandleAsync(
            new GerarProximoTituloCommand(
                _currentUser.IdCliente, _currentUser.Id, id,
                request?.Vencimento), ct);
        return resultado switch
        {
            GerarProximoTituloResult.Sucesso s => Ok(s.Titulos),
            GerarProximoTituloResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            GerarProximoTituloResult.JaGerado =>
                Conflict(new { Erro = "Título deste período já foi gerado." }),
            _ => NotFound(), // NaoEncontrado ou ModuloInativo, sem vazar
        };
    }

    /// <summary>Títulos do contrato, em ordem de número.</summary>
    [HttpGet("contratos/{id:guid}/titulos")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> TitulosDoContrato(Guid id, CancellationToken ct)
    {
        var resultado = await _titulosContratoHandler.HandleAsync(
            _currentUser.IdCliente, id, ct);
        return resultado switch
        {
            ListarTitulosContratoResult.Sucesso s => Ok(s.Titulos),
            _ => NotFound(),
        };
    }

    /// <summary>
    /// Títulos do vendedor com situação exibida (a_vencer/vencido
    /// calculados da data) e saldo em aberto.
    /// </summary>
    [HttpGet("titulos")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> ListarTitulos(
        [FromQuery] string? situacao,
        [FromQuery] string? clienteFinal,
        [FromQuery] Guid? contratoId,
        [FromQuery] int pagina = 1,
        [FromQuery] int tamanhoPagina = 20,
        CancellationToken ct = default)
    {
        var resultado = await _listarTitulosHandler.HandleAsync(
            new ListarTitulosQuery
            {
                IdCliente = _currentUser.IdCliente,
                Situacao = situacao,
                ClienteFinal = clienteFinal,
                ContratoId = contratoId,
                Pagina = pagina,
                TamanhoPagina = tamanhoPagina,
            }, ct);
        return resultado switch
        {
            ListarTitulosResult.Sucesso s => Ok(s.Pagina),
            ListarTitulosResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),
            _ => NotFound(),
        };
    }

    [HttpGet("contratos/{id:guid}/trilha")]
    [Authorize(Policy = "Leitor")]
    public async Task<IActionResult> TrilhaContrato(Guid id, CancellationToken ct)
    {
        var resultado = await _trilhaHandler.HandleAsync(
            _currentUser.IdCliente, id, ct);
        return resultado switch
        {
            ListarTrilhaResult.Sucesso s => Ok(s.Eventos),
            _ => NotFound(),
        };
    }
}

/// <summary>
/// Cadastro de contrato. As escolhas do vendedor vêm pré-selecionadas
/// com as sugestões aprovadas (0.2-A, 0.3 A2+B1, 0.4 B+D, D2 automático
/// com 7 dias de teste); ele pode mudar qualquer uma antes de salvar.
/// </summary>
public sealed record CriarContratoRequest(
    Guid LicencaId,
    string Tipo,
    string? Periodicidade,
    DateTime DataInicio,
    int DiaVencimento,
    string TipoContagem,
    int QuantidadeContratada,
    long PrecoUnitarioCentavos,
    decimal DescontoPercentual = 0,
    int PeriodoTesteDias = 7,
    int? NumeroParcelas = null,
    string? ReferenciaFiscal = null,
    bool GerarPrimeiroTituloAutomatico = true,
    string PoliticaPosQuitacao = "fim_vigencia_anterior",
    string RegraAmpliacao = "proximo_titulo",
    string RegraTransferencia = "transferencia_gratuita",
    string PoliticaDevolucao = "proporcional",
    ReguaEscolhaRequest? Regua = null);

public sealed record ReguaEscolhaRequest(
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias);

/// <summary>
/// Geração do próximo título (decisão D3). O vencimento é escolha
/// do vendedor; nulo usa a sugestão (primeiro título na data de
/// início, seguintes no dia de vencimento do contrato).
/// </summary>
public sealed record GerarProximoTituloRequest(DateTime? Vencimento = null);
