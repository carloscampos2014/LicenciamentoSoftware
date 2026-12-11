using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Queries;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Estado do módulo para o vendedor: flag e, com ela ligada, as
/// sugestões de régua para pré-selecionar no cadastro (decisão 0.1).
/// Com a flag desligada não expõe dado financeiro algum (D7).
/// </summary>
public sealed class ObterStatusFinanceiroHandler
{
    private readonly IContratoRepository _repo;

    public ObterStatusFinanceiroHandler(IContratoRepository repo) => _repo = repo;

    public async Task<StatusFinanceiroResult> HandleAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new StatusFinanceiroResult(false, []);

        var sugestoes = await _repo.ListarReguaGlobalAsync(ct);
        return new StatusFinanceiroResult(true, sugestoes);
    }
}

/// <summary>Licenças do vendedor ainda sem contrato, para o cadastro (D1).</summary>
public sealed class ListarLicencasDisponiveisHandler
{
    private readonly IContratoRepository _repo;

    public ListarLicencasDisponiveisHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarLicencasDisponiveisResult> HandleAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarLicencasDisponiveisResult.ModuloInativo();

        var itens = await _repo.ListarLicencasDisponiveisAsync(idCliente, ct);
        return new ListarLicencasDisponiveisResult.Sucesso(itens);
    }
}

public abstract record ListarLicencasDisponiveisResult
{
    private ListarLicencasDisponiveisResult() { }
    public sealed record Sucesso(IReadOnlyList<LicencaDisponivelResult> Itens)
        : ListarLicencasDisponiveisResult;
    public sealed record ModuloInativo : ListarLicencasDisponiveisResult;
}

/// <summary>Lista de contratos do vendedor, com filtros (tarefa 1.1).</summary>
public sealed class ListarContratosHandler
{
    private readonly IContratoRepository _repo;

    public ListarContratosHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarContratosResult> HandleAsync(
        ListarContratosQuery query, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(query.IdCliente, ct))
            return new ListarContratosResult.ModuloInativo();

        var pagina = await _repo.ListarAsync(
            query.IdCliente, query.Status, query.ClienteFinal,
            query.Periodicidade, query.Pagina, query.TamanhoPagina, ct);
        return new ListarContratosResult.Sucesso(pagina);
    }
}

public abstract record ListarContratosResult
{
    private ListarContratosResult() { }
    public sealed record Sucesso(PagedResult<ContratoResult> Pagina)
        : ListarContratosResult;
    public sealed record ModuloInativo : ListarContratosResult;
}

/// <summary>
/// Detalhe do contrato. Contrato de outro vendedor é
/// "não encontrado" — isolamento por tenant, sem vazar existência.
/// </summary>
public sealed class BuscarContratoPorIdHandler
{
    private readonly IContratoRepository _repo;

    public BuscarContratoPorIdHandler(IContratoRepository repo) => _repo = repo;

    public async Task<BuscarContratoResult> HandleAsync(
        Guid idCliente, Guid id, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new BuscarContratoResult.ModuloInativo();

        var detalhe = await _repo.BuscarPorIdAsync(idCliente, id, ct);
        return detalhe is null
            ? new BuscarContratoResult.NaoEncontrado()
            : new BuscarContratoResult.Sucesso(detalhe);
    }
}

public abstract record BuscarContratoResult
{
    private BuscarContratoResult() { }
    public sealed record Sucesso(ContratoDetalheResult Contrato) : BuscarContratoResult;
    public sealed record NaoEncontrado : BuscarContratoResult;
    public sealed record ModuloInativo : BuscarContratoResult;
}

/// <summary>Trilha de auditoria do contrato, em ordem (seção 4.7).</summary>
public sealed class ListarTrilhaContratoHandler
{
    private readonly IContratoRepository _repo;

    public ListarTrilhaContratoHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarTrilhaResult> HandleAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarTrilhaResult.ModuloInativo();

        // Contrato de outro vendedor: não encontrado, sem vazar trilha.
        var contrato = await _repo.BuscarPorIdAsync(idCliente, contratoId, ct);
        if (contrato is null)
            return new ListarTrilhaResult.NaoEncontrado();

        var eventos = await _repo.ListarTrilhaAsync(idCliente, contratoId, ct);
        return new ListarTrilhaResult.Sucesso(eventos);
    }
}

public abstract record ListarTrilhaResult
{
    private ListarTrilhaResult() { }
    public sealed record Sucesso(IReadOnlyList<EventoTrilhaResult> Eventos)
        : ListarTrilhaResult;
    public sealed record NaoEncontrado : ListarTrilhaResult;
    public sealed record ModuloInativo : ListarTrilhaResult;
}
