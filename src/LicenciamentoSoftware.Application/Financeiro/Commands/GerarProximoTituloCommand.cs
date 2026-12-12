namespace LicenciamentoSoftware.Application.Financeiro.Commands;

/// <summary>
/// Geração manual do próximo título do contrato (decisão D3):
/// um período por vez, sem lote, com o vencimento escolhido pelo
/// vendedor. Vencimento nulo = sugestão do sistema (primeiro
/// título na data de início — D2; seguintes no dia do contrato).
/// IdCliente/IdUsuario vêm sempre do JWT. Na compra única sem
/// títulos, gera a parcela única ou todas as parcelas de uma vez
/// (D2); compra única com títulos não tem próximo título.
/// </summary>
public sealed record GerarProximoTituloCommand(
    Guid IdCliente,
    Guid? IdUsuario,
    Guid ContratoId,
    DateTime? Vencimento);
