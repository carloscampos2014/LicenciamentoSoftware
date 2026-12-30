using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Queries;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Sugestões de régua para pré-selecionar no cadastro
/// (decisão 0.1). O financeiro está sempre disponível para
/// toda conta (controle da flag removido por decisão de
/// Carlos em 30/12/2026); o endpoint financeiro/status
/// serve só estas sugestões.
/// </summary>
public sealed class ObterStatusFinanceiroHandler
{
    private readonly IContratoRepository _repo;

    public ObterStatusFinanceiroHandler(IContratoRepository repo) => _repo = repo;

    public async Task<StatusFinanceiroResult> HandleAsync(
        CancellationToken ct = default)
    {
        var sugestoes = await _repo.ListarReguaGlobalAsync(ct);
        return new StatusFinanceiroResult(sugestoes);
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
        var itens = await _repo.ListarLicencasDisponiveisAsync(idCliente, ct);
        return new ListarLicencasDisponiveisResult.Sucesso(itens);
    }
}

public abstract record ListarLicencasDisponiveisResult
{
    private ListarLicencasDisponiveisResult() { }
    public sealed record Sucesso(IReadOnlyList<LicencaDisponivelResult> Itens)
        : ListarLicencasDisponiveisResult;
}

/// <summary>Lista de contratos do vendedor, com filtros (tarefa 1.1).</summary>
public sealed class ListarContratosHandler
{
    private readonly IContratoRepository _repo;

    public ListarContratosHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarContratosResult> HandleAsync(
        ListarContratosQuery query, CancellationToken ct = default)
    {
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
}

/// <summary>Trilha de auditoria do contrato, em ordem (seção 4.7).</summary>
public sealed class ListarTrilhaContratoHandler
{
    private readonly IContratoRepository _repo;

    public ListarTrilhaContratoHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarTrilhaResult> HandleAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default)
    {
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
}
