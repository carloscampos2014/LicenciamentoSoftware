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
    DateTime CriadoEm,
    DateTime? ProximoVencimento = null);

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
    bool LicencaProvisoria = false,
    int? QuantidadePendente = null);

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
/// vencido calculados da data, saldo de principal em aberto,
/// encargos abertos recalculados no dia (tarefa 2.2, decisão
/// E3: multa, juros e total devido separados) e componentes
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
    DateTime CriadoEm,
    int DiasAtraso = 0,
    long MultaCentavos = 0,
    long JurosCentavos = 0,
    long TotalDevidoCentavos = 0);

/// <summary>
/// Geração do próximo título (D3): vencimento escolhido pelo
/// vendedor; nulo usa a sugestão do sistema.
/// </summary>
public sealed record GerarProximoTituloRequest(DateTime? Vencimento = null);

/// <summary>
/// Lançamento de baixa ou estorno (tarefa 1.4, decisão D5).
/// Estorno tem valor negativo e aponta a baixa original. A
/// decomposição (tarefa 2.2, decisão E3) diz quanto abateu de
/// juros, multa e principal; null em lançamento anterior à
/// Fase 2.
/// </summary>
public sealed record BaixaResult(
    Guid Id,
    Guid TituloId,
    Guid ContratoId,
    string Tipo,
    long ValorCentavos,
    DateTime DataBaixa,
    string? FormaRecebimento,
    string Origem,
    string? Observacao,
    Guid? RegistradoPor,
    Guid? EstornoDeId,
    DateTime CriadoEm,
    long? ValorJurosCentavos = null,
    long? ValorMultaCentavos = null,
    long? ValorPrincipalCentavos = null);

/// <summary>
/// Baixa manual (D5): valor em centavos, forma da lista fechada
/// (pix_manual, transferencia, boleto, cartao, dinheiro, outro),
/// data retroativa pode, futura não.
/// </summary>
public sealed record RegistrarBaixaRequest(
    DateTime DataBaixa,
    long ValorCentavos,
    string FormaRecebimento,
    string? Observacao = null);

/// <summary>Estorno de baixa: motivo obrigatório (D5).</summary>
public sealed record EstornarBaixaRequest(string Motivo);

/// <summary>
/// Resultado da baixa/estorno: lançamento, título atualizado,
/// vigência recalculada e se o lançamento quitou o título.
/// </summary>
public sealed record BaixaRegistradaResult(
    BaixaResult Baixa,
    TituloResult Titulo,
    DateTime VigenciaFim,
    bool QuitouTitulo);

/// <summary>
/// Ampliação/redução de quantidade (tarefa 1.5): quantidade nova,
/// data (nula = hoje), motivo para a trilha e vencimento do
/// título de ampliação quando a regra cobra na hora.
/// </summary>
public sealed record AlterarQuantidadeRequest(
    int QuantidadeNova,
    DateTime? Data = null,
    string? Motivo = null,
    DateTime? VencimentoTitulo = null);

/// <summary>
/// Resultado da ampliação/redução: antes/depois, pendência
/// resultante, título gerado quando houve cobrança na hora e
/// quando a mudança vale (Efeito).
/// </summary>
public sealed record QuantidadeAlteradaResult(
    ContratoDetalheResult Contrato,
    string TipoAlteracao,
    int QuantidadeAntes,
    int QuantidadeDepois,
    int? QuantidadePendente,
    TituloResult? TituloGerado,
    string Efeito);


/// <summary>
/// Faixa da previsão simples (tarefa 1.6): soma dos saldos de
/// principal dos títulos abertos com vencimento na faixa, com
/// o intervalo e os encargos abertos da faixa recalculados no
/// dia (tarefa 2.2, decisão E3).
/// </summary>
public sealed record FaixaResumoResult(
    long TotalCentavos,
    int QuantidadeTitulos,
    DateTime? Inicio,
    DateTime? Fim,
    long MultaCentavos = 0,
    long JurosCentavos = 0,
    long TotalDevidoCentavos = 0);

/// <summary>
/// Resumo do vendedor (tarefa 1.6): vencidos, próximos 30 dias e
/// mês seguinte, calculados dos títulos em aberto no servidor.
/// </summary>
public sealed record ResumoFinanceiroResult(
    DateTime DataReferencia,
    FaixaResumoResult Vencidos,
    FaixaResumoResult Proximos30Dias,
    FaixaResumoResult MesSeguinte);
