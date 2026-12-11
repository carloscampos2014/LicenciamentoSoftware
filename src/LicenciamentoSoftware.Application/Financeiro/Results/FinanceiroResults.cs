namespace LicenciamentoSoftware.Application.Financeiro.Results;

/// <summary>
/// Estado do módulo financeiro para o vendedor. Com a flag desligada,
/// ModuloAtivo é false e nenhuma sugestão/dado financeiro é exposto
/// (decisão D7) — é só o sinal para esconder o menu na tela.
/// </summary>
public sealed record StatusFinanceiroResult(
    bool ModuloAtivo,
    IReadOnlyList<ReguaSugestaoResult> SugestoesRegua);

/// <summary>
/// Sugestão de prazos da régua por periodicidade, lida dos padrões
/// globais semeados na V012 (decisão 0.1) — prazos são dados, nunca
/// constantes no código. A tela pré-seleciona; o vendedor pode mudar.
/// </summary>
public sealed record ReguaSugestaoResult(
    string Periodicidade,
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias);

/// <summary>
/// Licença existente do vendedor ainda não vinculada a nenhum
/// contrato (decisão D1) — é o que o cadastro de contrato oferece
/// para seleção. Produto e cliente final vêm herdados dela.
/// </summary>
public sealed record LicencaDisponivelResult(
    Guid Id,
    string AplicativoTitulo,
    Guid ClienteFinalId,
    string ClienteFinalRazaoSocial,
    string ClienteFinalDocumento,
    string ClienteFinalEmail,
    bool Ativo,
    string? TipoContagemSugerido,
    int? QuantidadeSugerida,
    DateTime? VigenciaFim);

/// <summary>Contrato na lista do vendedor (tarefas 1.1/1.2).</summary>
public sealed record ContratoResult(
    Guid Id,
    Guid LicencaId,
    Guid? ClienteFinalId,
    string ClienteNome,
    string? AplicativoTitulo,
    string Tipo,
    string? Periodicidade,
    string CicloPorExtenso,
    string? TipoContagem,
    int QuantidadeContratada,
    long? PrecoUnitarioCentavos,
    decimal DescontoPercentual,
    long ValorPeriodoCentavos,
    long EquivalenteMensalCentavos,
    DateTime? DataInicio,
    int? DiaVencimento,
    int PeriodoTesteDias,
    int? NumeroParcelas,
    string Status,
    DateTime CriadoEm);

/// <summary>Detalhe do contrato, com escolhas do vendedor e régua vigente.</summary>
public sealed record ContratoDetalheResult(
    Guid Id,
    Guid LicencaId,
    Guid? ClienteFinalId,
    string ClienteNome,
    string? ClienteDocumento,
    string? ClienteContato,
    string? AplicativoTitulo,
    bool? LicencaAtivo,
    DateTime? LicencaVigenciaFim,
    string Tipo,
    string? Periodicidade,
    string CicloPorExtenso,
    string? TipoContagem,
    int QuantidadeContratada,
    long? PrecoUnitarioCentavos,
    decimal DescontoPercentual,
    long ValorPeriodoCentavos,
    long EquivalenteMensalCentavos,
    DateTime? DataInicio,
    int? DiaVencimento,
    int PeriodoTesteDias,
    int? NumeroParcelas,
    bool GerarPrimeiroTituloAutomatico,
    string? PoliticaPosQuitacao,
    string? RegraAmpliacao,
    string? RegraTransferencia,
    string? PoliticaDevolucao,
    string? ReferenciaFiscal,
    string Status,
    int? ReguaDiasCarencia,
    int? ReguaDiasAteRestrito,
    int? ReguaDiasAteSuspensao,
    int? ReguaPrazoXDias,
    DateTime CriadoEm,
    // Compra única ainda não quitada por completo: licença
    // provisória até a última quitação (tarefa 1.3). Assinatura
    // nunca é provisória por este critério.
    bool LicencaProvisoria = false);

/// <summary>Evento da trilha de auditoria do contrato (seção 4.7 da spec).</summary>
public sealed record EventoTrilhaResult(
    Guid Id,
    string TipoEvento,
    string? Descricao,
    string Ator,
    DateTime CriadoEm);

/// <summary>
/// Título a receber do vendedor (tarefa 1.3). Status é o gravado
/// (aberto/baixado/cancelado); SituacaoExibida acrescenta a_vencer
/// e vencido, calculados da data — "renegociado" só na Fase 2.
/// Saldo = valor - baixas (parcial abate, quitação zera). Os
/// componentes fotografados mostram a conta aberta do valor (D4).
/// </summary>
public sealed record TituloResult(
    Guid Id,
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    int Numero,
    string Tipo,
    long ValorCentavos,
    long SaldoCentavos,
    DateTime Vencimento,
    DateTime? PeriodoInicio,
    DateTime? PeriodoFim,
    string Status,
    string SituacaoExibida,
    int? QuantidadeFotografada,
    long? PrecoUnitarioCentavos,
    int? MesesFotografados,
    decimal? DescontoPercentual,
    DateTime CriadoEm);
