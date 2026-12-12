namespace LicenciamentoSoftware.Application.Financeiro.Commands;

/// <summary>
/// Ampliação ou redução de quantidade do contrato (tarefa 1.5,
/// decisões 0.3/D6): registrada com quantidade nova, data e
/// motivo, sempre com evento de trilha antes/depois.
///
/// Ampliação libera o uso na hora — a quantidade da licença sobe
/// no registro; a cobrança segue a regra gravada no contrato
/// (sugestão A2: só entra no próximo título; A1: título pro-rata
/// dos dias restantes do período corrente). Redução só vale do
/// período seguinte, no uso e na cobrança: fica como quantidade
/// pendente até o próximo título ser gerado. Voltar à quantidade
/// vigente com redução pendente cancela a pendência.
///
/// Data nula = hoje; data futura é rejeitada (como a baixa, D5).
/// VencimentoTitulo é o vencimento escolhido pelo vendedor para
/// o título pro-rata/parcela de ampliação, quando um nasce;
/// nulo = data da alteração. IdCliente/IdUsuario vêm do JWT.
/// </summary>
public sealed record AlterarQuantidadeCommand(
    Guid IdCliente,
    Guid? IdUsuario,
    Guid ContratoId,
    int QuantidadeNova,
    DateTime? Data,
    string? Motivo,
    DateTime? VencimentoTitulo);
