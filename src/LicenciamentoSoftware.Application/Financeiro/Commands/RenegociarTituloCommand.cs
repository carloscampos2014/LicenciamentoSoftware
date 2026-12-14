namespace LicenciamentoSoftware.Application.Financeiro.Commands;

/// <summary>
/// Renegociação de um título em aberto (tarefa 2.7, decisão
/// E4), nas três formas da spec: "reagendar" (novo vencimento
/// do saldo), "parcelamento" (parcelas mensais do atrasado a
/// partir do primeiro vencimento escolhido) e "juncao" (saldo
/// juntado ao valor do período seguinte num título só, com
/// vencimento escolhido — nulo usa a sugestão do vencimento do
/// período seguinte). Encargos abertos são incorporados por
/// padrão; ValorPerdoadoCentavos perdoa parte ou tudo deles,
/// com motivo obrigatório registrado na trilha — perdão nunca
/// é baixa. IdCliente/IdUsuario vêm sempre do JWT.
/// </summary>
public sealed record RenegociarTituloCommand(
    Guid IdCliente,
    Guid? IdUsuario,
    Guid TituloId,
    string Forma,
    DateTime? Vencimento = null,
    int? NumeroParcelas = null,
    long ValorPerdoadoCentavos = 0,
    string? MotivoPerdao = null);
