namespace LicenciamentoSoftware.Application.Financeiro.Commands;

/// <summary>
/// Prazos da régua escolhidos pelo vendedor no cadastro (decisão 0.1).
/// Nulo = usar a sugestão proporcional semeada como padrão global.
/// </summary>
public sealed record ReguaEscolha(
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias);

/// <summary>
/// Cadastro de contrato sobre licença existente sem contrato
/// (decisão D1). IdCliente e IdUsuario vêm sempre do JWT, nunca do
/// corpo da requisição. O valor total NÃO faz parte do comando:
/// é calculado no servidor (decisão D4, tarefa 1.2).
/// </summary>
public sealed record CriarContratoCommand(
    Guid IdCliente,
    Guid? IdUsuario,
    Guid LicencaId,
    string Tipo,
    string? Periodicidade,
    DateTime DataInicio,
    int DiaVencimento,
    int PeriodoTesteDias,
    string TipoContagem,
    int QuantidadeContratada,
    long PrecoUnitarioCentavos,
    decimal DescontoPercentual,
    int? NumeroParcelas,
    string? ReferenciaFiscal,
    bool GerarPrimeiroTituloAutomatico,
    string PoliticaPosQuitacao,
    string RegraAmpliacao,
    string RegraTransferencia,
    string PoliticaDevolucao,
    ReguaEscolha? Regua);
