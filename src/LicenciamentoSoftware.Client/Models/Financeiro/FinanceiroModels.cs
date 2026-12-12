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
    DateTime CriadoEm,
    bool LicencaProvisoria = false);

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

/// <summary>
/// Título a receber (tarefa 1.3): situação exibida com a_vencer/
/// vencido calculados da data, saldo em aberto e componentes
/// fotografados do valor (conta aberta, decisão D4).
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

/// <summary>
/// Geração do próximo título (D3): vencimento escolhido pelo
/// vendedor; nulo usa a sugestão do sistema.
/// </summary>
public sealed record GerarProximoTituloRequest(DateTime? Vencimento = null);
