using LicenciamentoSoftware.Application.Common;

namespace LicenciamentoSoftware.Application.Financeiro.Queries;

/// <summary>
/// Lista de títulos do vendedor (tarefa 1.3). Situacao é a situação
/// EXIBIDA: aberto, a_vencer, vencido, baixado ou cancelado —
/// a_vencer/vencido calculados da data, sem status gravado.
/// </summary>
public sealed record ListarTitulosQuery : PagedQuery
{
    public Guid IdCliente { get; init; }
    public string? Situacao { get; init; }
    public string? ClienteFinal { get; init; }
    public Guid? ContratoId { get; init; }
    // Filtro por vencimento (tarefa 1.6), inclusivo nos dois lados.
    public DateTime? VencimentoDe { get; init; }
    public DateTime? VencimentoAte { get; init; }
}
