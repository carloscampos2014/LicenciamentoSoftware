namespace LicenciamentoSoftware.Client.Models.Financeiro;

/// <summary>Estado do módulo financeiro do vendedor (flag + sugestões).</summary>
public sealed record StatusFinanceiroResult(
    bool ModuloAtivo,
    IReadOnlyList<ReguaSugestaoResult> SugestoesRegua);

public sealed record ReguaSugestaoResult(
    string Periodicidade,
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias);

/// <summary>Licença existente sem contrato, para o cadastro (D1).</summary>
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
    DateTime CriadoEm);

public sealed record EventoTrilhaResult(
    Guid Id,
    string TipoEvento,
    string? Descricao,
    string Ator,
    DateTime CriadoEm);

/// <summary>
/// Cadastro de contrato. Escolhas do vendedor pré-selecionadas com
/// as sugestões aprovadas; o valor total não é enviado — o servidor
/// calcula (decisão D4).
/// </summary>
public sealed record CriarContratoRequest(
    Guid LicencaId,
    string Tipo,
    string? Periodicidade,
    DateTime DataInicio,
    int DiaVencimento,
    string TipoContagem,
    int QuantidadeContratada,
    long PrecoUnitarioCentavos,
    decimal DescontoPercentual = 0,
    int PeriodoTesteDias = 7,
    int? NumeroParcelas = null,
    string? ReferenciaFiscal = null,
    bool GerarPrimeiroTituloAutomatico = true,
    string PoliticaPosQuitacao = "fim_vigencia_anterior",
    string RegraAmpliacao = "proximo_titulo",
    string RegraTransferencia = "transferencia_gratuita",
    string PoliticaDevolucao = "proporcional",
    ReguaEscolhaRequest? Regua = null);

public sealed record ReguaEscolhaRequest(
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias);
