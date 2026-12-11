using LicenciamentoSoftware.Application.Common;

namespace LicenciamentoSoftware.Application.Financeiro.Queries;

public sealed record ListarContratosQuery : PagedQuery
{
    public Guid IdCliente { get; init; }
    public string? Status { get; init; }
    public string? ClienteFinal { get; init; }
    public string? Periodicidade { get; init; }
}
