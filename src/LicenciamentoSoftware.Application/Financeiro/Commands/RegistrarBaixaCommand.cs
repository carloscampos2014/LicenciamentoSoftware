namespace LicenciamentoSoftware.Application.Financeiro.Commands;

/// <summary>
/// Baixa manual de um título (tarefa 1.4, decisão D5): data do
/// recebimento (retroativa pode, futura não), valor recebido em
/// centavos e forma de recebimento da lista fechada. Parcial só
/// abate o saldo; quitação estende a vigência em um período
/// conforme a política gravada no contrato. IdCliente/IdUsuario
/// vêm sempre do JWT.
/// </summary>
public sealed record RegistrarBaixaCommand(
    Guid IdCliente,
    Guid? IdUsuario,
    Guid TituloId,
    DateTime DataBaixa,
    long ValorCentavos,
    string FormaRecebimento,
    string? Observacao);

/// <summary>
/// Estorno de uma baixa (tarefa 1.4, decisão D5): lançamento
/// negativo do valor integral da baixa original, com motivo
/// obrigatório, restrito ao AdministradorCliente (papel conferido
/// no endpoint). A baixa original permanece, imutável; a vigência
/// é recalculada dos títulos quitados. IdCliente/IdUsuario vêm
/// sempre do JWT.
/// </summary>
public sealed record EstornarBaixaCommand(
    Guid IdCliente,
    Guid? IdUsuario,
    Guid BaixaId,
    string Motivo);
