using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Lista de faturas do vendedor (Fase 3, tarefa 3.4,
/// spec 4.4): fotografia da emissão com status derivado
/// na leitura. Flag desligada responde módulo inativo,
/// sem vazar dado (D7); o PDF baixável é a tarefa 3.5.
/// </summary>
public sealed class ListarFaturasHandler
{
    private readonly IContratoRepository _repo;

    public ListarFaturasHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarFaturasResult> HandleAsync(
        Guid idCliente, string? status, string? clienteFinal,
        Guid? contratoId, int pagina, int tamanhoPagina,
        CancellationToken ct = default)
    {
        if (status is not null
            && status is not ("a_vencer" or "vencida" or "paga"
                or "renegociada" or "cancelada"))
            return new ListarFaturasResult.Invalido(
                ["Status inválido: use a_vencer, vencida, paga, renegociada ou cancelada."]);

        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarFaturasResult.ModuloInativo();

        var resultado = await _repo.ListarFaturasAsync(
            idCliente, status, clienteFinal, contratoId,
            Math.Max(pagina, 1),
            Math.Clamp(tamanhoPagina, 1, 100), ct);
        return new ListarFaturasResult.Sucesso(resultado);
    }
}

public abstract record ListarFaturasResult
{
    private ListarFaturasResult() { }
    public sealed record Sucesso(PagedResult<FaturaResult> Pagina)
        : ListarFaturasResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : ListarFaturasResult;
    public sealed record ModuloInativo : ListarFaturasResult;
}

/// <summary>
/// Detalhe da fatura do vendedor, com a cadeia
/// original → substituta navegável (spec 4.2). Fatura
/// de outro vendedor ou flag desligada: não encontrada,
/// sem vazar dado.
/// </summary>
public sealed class BuscarFaturaHandler
{
    private readonly IContratoRepository _repo;

    public BuscarFaturaHandler(IContratoRepository repo) => _repo = repo;

    public async Task<BuscarFaturaResult> HandleAsync(
        Guid idCliente, Guid faturaId,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new BuscarFaturaResult.NaoEncontrada();

        var fatura = await _repo.BuscarFaturaAsync(
            idCliente, faturaId, ct);
        return fatura is null
            ? new BuscarFaturaResult.NaoEncontrada()
            : new BuscarFaturaResult.Sucesso(fatura);
    }
}

public abstract record BuscarFaturaResult
{
    private BuscarFaturaResult() { }
    public sealed record Sucesso(FaturaResult Fatura)
        : BuscarFaturaResult;
    public sealed record NaoEncontrada : BuscarFaturaResult;
}

/// <summary>
/// Emissão sob demanda da fatura de título anterior à
/// Fase 3 (decisão F5): uma a uma, pela tela, sem
/// geração retroativa em massa no deploy. Título que já
/// tem fatura devolve a existente — emitir de novo é
/// no-op idempotente, nunca duplicata nem número novo.
/// Título de outro vendedor ou flag desligada: 404.
/// </summary>
public sealed class EmitirFaturaTituloHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;

    public EmitirFaturaTituloHandler(
        IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<EmitirFaturaResult> HandleAsync(
        Guid idCliente, Guid? idUsuario, Guid tituloId,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new EmitirFaturaResult.NaoEncontrada();

        var titulo = await _repo.BuscarTituloDoVendedorAsync(
            idCliente, tituloId, ct);
        if (titulo is null)
            return new EmitirFaturaResult.NaoEncontrada();

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            var fatura = await _repo.EmitirFaturaAsync(
                _uow.Connection, _uow.Transaction,
                tituloId, idUsuario, "sob_demanda", ct);
            if (fatura is null)
            {
                await _uow.RollbackAsync(ct);
                return new EmitirFaturaResult.NaoEncontrada();
            }
            await _uow.CommitAsync(ct);
            return new EmitirFaturaResult.Sucesso(fatura);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }
    }
}

public abstract record EmitirFaturaResult
{
    private EmitirFaturaResult() { }
    public sealed record Sucesso(FaturaResult Fatura)
        : EmitirFaturaResult;
    public sealed record NaoEncontrada : EmitirFaturaResult;
}
