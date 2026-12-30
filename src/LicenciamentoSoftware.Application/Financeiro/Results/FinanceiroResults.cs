using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Results;

/// <summary>
/// Sugestões de régua para pré-seleção no cadastro de
/// contrato (decisão 0.1) — é só o que o endpoint
/// financeiro/status devolve. O financeiro está sempre
/// disponível para toda conta (controle da flag removido
/// por decisão de Carlos em 30/12/2026).
/// </summary>
public sealed record StatusFinanceiroResult(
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
    int PrazoXDias,
    // Sugestões da Fase 2 (tarefa 2.6): cancelamento (E5) e
    // encargos (E3), lidas dos padrões globais semeados — a tela
    // de cadastro pré-seleciona; o vendedor pode mudar ou zerar.
    int DiasAteCancelamento = 90,
    decimal MultaPercentual = 2,
    decimal JurosMensalPercentual = 1);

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
    DateTime CriadoEm,
    // Menor vencimento entre os títulos abertos do contrato
    // (tarefa 1.6); null quando não há título aberto.
    DateTime? ProximoVencimento = null);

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
    bool LicencaProvisoria = false,
    // Redução registrada e ainda não vigente (tarefa 1.5, D6):
    // entra no uso e na cobrança quando o próximo título é
    // gerado. Null = nenhuma redução pendente.
    int? QuantidadePendente = null,
    // Escolhas da régua gravadas no contrato (tarefa 2.6):
    // modo de aplicação dos estágios duros (E2), adiamento de
    // fim de semana (E7), cancelamento e encargos vigentes
    // (E5/E3) e a devolução proporcional registrada no
    // cancelamento confirmado (E5), quando houver.
    string? ModoAplicacaoEstagios = null,
    bool AdiarEfeitoFimSemana = false,
    int? ReguaDiasAteCancelamento = null,
    decimal? ReguaMultaPercentual = null,
    decimal? ReguaJurosMensalPercentual = null,
    long? DevolucaoProporcionalCentavos = null,
    // Antecedência da geração automática do próximo título
    // (Fase 3, decisão F2): 10 ou 5 dias, gravada no contrato.
    int AntecedenciaGeracaoDias = 10,
    // Troca de periodicidade registrada e ainda não
    // vigente (Fase 5, tarefa 5.6, decisão H7): entra
    // quando o próximo título é gerado, sem mudar
    // título já gerado — mesmo desenho da redução de
    // quantidade pendente (D6). Nulos = nenhuma troca
    // pendente. InicioCicloAtual é a âncora dos ciclos
    // depois de uma troca já aplicada; nulo = ciclos
    // andam da data de início.
    string? PeriodicidadePendente = null,
    long? PrecoUnitarioPendenteCentavos = null,
    decimal? DescontoPendentePercentual = null,
    DateTime? InicioCicloAtual = null);

/// <summary>
/// Contrato candidato à geração automática do próximo título
/// (Fase 3, tarefa 3.1): só os ids e a antecedência gravada,
/// para o job varrer em lotes sem carregar a carteira inteira
/// (VM com pouca memória). O detalhe e os títulos são lidos
/// por contrato, tenant-scoped, na hora de gerar.
/// </summary>
public sealed record ContratoGeracaoAutomaticaResult(
    Guid IdCliente,
    Guid ContratoId,
    int AntecedenciaGeracaoDias);

/// <summary>
/// Contrato candidato à detecção automática dos estágios 1 e
/// 2 (Fase 3, tarefa 3.2): só os ids, para o job varrer em
/// lotes sem carregar a carteira inteira. A régua de cada um
/// é lida por contrato, tenant-scoped, na hora de detectar.
/// </summary>
public sealed record ContratoDeteccaoEstagiosResult(
    Guid IdCliente,
    Guid ContratoId);

/// <summary>
/// Contrato candidato à aplicação automática dos estágios
/// 3 (restrito) e 4 (suspenso) (Fase 5, tarefa 5.4,
/// decisão H2): só os ids, para o job das 00:55 varrer em
/// lotes sem carregar a carteira inteira. A régua de cada
/// um é lida por contrato, tenant-scoped, na hora de
/// aplicar — sem flag do vendedor, para todos.
/// </summary>
public sealed record ContratoAplicacaoEstagiosResult(
    Guid IdCliente,
    Guid ContratoId);

/// <summary>
/// Desfecho do registro transacional de uma aplicação
/// automática de estágio (tarefa 5.4): aplicada agora, já
/// estava aplicada (rodar o job de novo é no-op, sem
/// trilha duplicada) ou barrada porque o aviso de
/// tolerância da tarefa 3.3 ainda não foi tentado para o
/// título que manda (H2: nunca antes do aviso).
/// </summary>
public enum AplicacaoEstagioAutomaticoRegistro
{
    Aplicado,
    JaAplicado,
    SemAvisoTolerancia,
}

/// <summary>
/// Última transição de estágio registrada na trilha pela
/// detecção automática (Fase 3, tarefa 3.2): estágio 1/2
/// enquanto o contrato está no episódio de atraso, 0 quando
/// o retorno a a_vencer já foi registrado. É o estado que
/// torna a detecção idempotente sem tabela nova — a trilha
/// (spec 4.5) é o registro, e a tarefa 3.3 lê o marco dela.
/// </summary>
public sealed record UltimaTransicaoEstagioResult(
    int Estagio,
    Guid? TituloId,
    DateTime? DataReferencia);

/// <summary>
/// Contrato candidato aos avisos automáticos de cobrança
/// (Fase 3, tarefa 3.3): só os ids, para o job varrer em
/// lotes sem carregar a carteira inteira. A régua e os
/// dados de envio de cada um são lidos por contrato,
/// tenant-scoped, na hora de avisar.
/// </summary>
public sealed record ContratoAvisoCobrancaResult(
    Guid IdCliente,
    Guid ContratoId);

/// <summary>
/// Dados de envio do aviso de cobrança de um contrato
/// (tarefa 3.3, decisão F3): vendedor (nome para o
/// "&lt;Vendedor&gt; via LicenseManager" e e-mail para o
/// responder-para) e cliente final (destinatário é o
/// e-mail de cobrança corrigido, ou o cadastrado;
/// opt-out suprime o envio automático). Tenant-scoped:
/// contrato de outro vendedor devolve null.
/// </summary>
public sealed record DadosAvisoContratoResult(
    string VendedorNome,
    string VendedorEmail,
    Guid? ClienteFinalId,
    string? ClienteFinalNome,
    string? ClienteFinalEmail,
    string? EmailCobranca,
    bool AvisosOptOut,
    string? AplicativoTitulo);

/// <summary>
/// Aviso de cobrança a registrar (tarefa 3.3): marco,
/// canal, destinatário, resultado/motivo e a fotografia
/// do que foi anunciado (valor, vencimento, próximo
/// estágio e sua data exata). A unicidade
/// (título, marco, canal) no banco é a idempotência.
/// </summary>
public sealed record AvisoCobrancaRegistro(
    Guid IdCliente,
    Guid ContratoId,
    Guid TituloId,
    Guid? ClienteFinalId,
    string Marco,
    string Destinatario,
    string Resultado,
    string? Motivo,
    long ValorCentavos,
    DateTime Vencimento,
    DateTime DataMarco,
    DateTime DataReferencia,
    int? ProximoEstagio,
    DateTime? ProximoMarcoEm);

/// <summary>
/// Último aviso de cobrança de um contrato, para a tela
/// de Inadimplência mostrar falha/supressão ao vendedor
/// cobrar pelo canal dele (decisão F7).
/// </summary>
public sealed record UltimoAvisoContratoResult(
    Guid ContratoId,
    string Marco,
    string Resultado,
    string? Motivo,
    string Destinatario,
    DateTime CriadoEm);

/// <summary>
/// E-mail de cobrança e opt-out do cliente final depois
/// da correção do vendedor (tarefa 3.3, decisão F3).
/// EmailCobranca nulo = volta a valer o e-mail cadastrado.
/// </summary>
public sealed record ClienteFinalAvisosResult(
    Guid ClienteFinalId,
    string? EmailCobranca,
    bool AvisosOptOut);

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
/// e vencido, calculados da data. SaldoCentavos é o saldo de
/// PRINCIPAL (valor menos o principal abatido pelas baixas);
/// Multa/Juros são os encargos abertos recalculados no dia da
/// consulta (tarefa 2.2, decisão E3) e TotalDevidoCentavos é
/// principal + encargos — a composição aberta que toda tela de
/// cobrança mostra. Título a vencer não tem encargo; título
/// fechado não acumula (o encargo dele é o que a decomposição
/// das baixas registrou). Os componentes fotografados mostram
/// a conta aberta do valor (D4).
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
    long TotalDevidoCentavos = 0,
    // Cadeia da renegociação (tarefa 2.7, decisão E4): título
    // do acordo aponta o original renegociado; null nos demais.
    Guid? TituloOrigemId = null,
    // Fatura do título (Fase 3, tarefa 3.4): todo título novo
    // nasce com a dele; null só em título anterior à Fase 3
    // ainda sem emissão sob demanda pela tela (F5).
    Guid? FaturaId = null,
    string? FaturaNumero = null,
    string? FaturaStatus = null);

/// <summary>
/// Lançamento de baixa ou estorno de um título (tarefa 1.4,
/// decisão D5). Imutável: correção é um novo lançamento de
/// estorno (valor negativo, EstornoDeId apontando a baixa
/// original), nunca edição. A decomposição (tarefa 2.2,
/// decisão E3) diz quanto do valor abateu juros, multa e
/// principal, nessa ordem; no estorno ela repete a da baixa
/// original e o sinal vem do tipo. Null = lançamento
/// anterior à Fase 2, sem decomposição registrada. Baixa
/// automática do Pix (tarefa 4.5, decisão G5) traz forma
/// "pix_automatico", origem "automatica", o id da transação
/// do provedor e a diferença de tolerância absorvida
/// (fotografado menos recebido, até R$ 1,00 para menos ou
/// para mais; zero no exato e no manual).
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
    long? ValorPrincipalCentavos = null,
    string? IdTransacaoProvedor = null,
    long DiferencaToleranciaCentavos = 0);

/// <summary>
/// Resultado de registrar baixa ou estorno: o lançamento gravado,
/// o título já atualizado (saldo/situação), a vigência da licença
/// recalculada dos títulos quitados (seção 4.3) e se este
/// lançamento quitou o título.
/// </summary>
public sealed record BaixaRegistradaResult(
    BaixaResult Baixa,
    TituloResult Titulo,
    DateTime VigenciaFim,
    bool QuitouTitulo);

/// <summary>
/// Resultado da ampliação/redução de quantidade (tarefa 1.5,
/// decisões 0.3/D6): contrato já atualizado, antes/depois, a
/// pendência resultante e o título gerado quando a regra do
/// contrato cobra na hora (A1 pro-rata na assinatura; parcela
/// avulsa do delta na compra única). Efeito diz quando a mudança
/// vale: "imediata_proximo_titulo" (A2), "imediata_pro_rata"
/// (A1), "imediata_compra_unica", "pendente_proximo_periodo"
/// (redução) ou "pendente_cancelada".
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
/// Uma faixa da previsão simples de entradas (tarefa 1.6): soma
/// dos saldos de PRINCIPAL dos títulos abertos cuja data de
/// vencimento cai na faixa — baixa parcial já abateu, título
/// baixado/cancelado não entra. Inicio/Fim delimitam a faixa
/// (null = aberta naquele lado: vencidos não têm início).
/// Multa/Juros são os encargos abertos dos títulos da faixa,
/// recalculados no dia (tarefa 2.2, decisão E3), e
/// TotalDevidoCentavos é principal + encargos: o resumo fala a
/// mesma conta das telas de título, sem fingir que o vencido
/// vale só o principal.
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
/// Resumo do vendedor (tarefa 1.6): previsão simples de entradas
/// calculada dos títulos em aberto — vencidos, próximos 30 dias
/// (hoje até hoje+30) e mês seguinte (mês civil seguinte ao
/// corrente). As faixas são janelas de leitura e podem se
/// sobrepor (um título do início do mês seguinte também está
/// nos próximos 30 dias); cada faixa mostra seu intervalo para
/// a leitura não fingir partição. DataReferencia é o "hoje" do
/// banco usado no cálculo, o mesmo da situação exibida.
/// </summary>
public sealed record ResumoFinanceiroResult(
    DateTime DataReferencia,
    FaixaResumoResult Vencidos,
    FaixaResumoResult Proximos30Dias,
    FaixaResumoResult MesSeguinte);

/// <summary>
/// Dados crus da régua de um contrato do vendedor (tarefa 2.1):
/// status do contrato, prazos vigentes da configuracao_regua,
/// modo de aplicação (E2), adiamento de fim de semana (E7) e os
/// títulos abertos com saldo. É a entrada do cálculo puro de
/// domínio — estágio nenhum vem gravado daqui (decisão E1).
/// </summary>
public sealed record DadosReguaContratoResult(
    string StatusContrato,
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias,
    int DiasAteCancelamento,
    string ModoAplicacaoEstagios,
    bool AdiarEfeitoFimSemana,
    IReadOnlyList<TituloAbertoRegua> TitulosAbertos,
    decimal MultaPercentual = 0,
    decimal JurosMensalPercentual = 0,
    IReadOnlyList<LancamentoTituloRegua>? Lancamentos = null,
    // Confirmação ativa do estágio duro (tarefa 2.6, E1/E2):
    // estágio aplicado confirmado pelo vendedor, quando houver.
    int? EstagioConfirmado = null,
    Guid? ConfirmacaoId = null,
    DateTime? ConfirmadoEm = null,
    string? ConfirmacaoMotivo = null,
    // Identificação para a lista de inadimplência (2.6).
    Guid ContratoId = default,
    string? ClienteNome = null,
    string? AplicativoTitulo = null,
    long? DevolucaoProporcionalCentavos = null,
    // Cliente final do contrato e avisos de cobrança
    // (tarefa 3.3): a tela de Inadimplência corrige o
    // e-mail e registra o opt-out a partir do contrato.
    Guid? ClienteFinalId = null,
    string? EmailCobranca = null,
    bool AvisosOptOut = false);

/// <summary>
/// Lançamento (baixa/estorno) de um título aberto do contrato,
/// na decomposição da decisão E3 — entrada do cálculo de
/// encargos abertos do título que manda na régua (tarefa 2.2).
/// </summary>
public sealed record LancamentoTituloRegua(
    Guid TituloId,
    LancamentoEncargos Lancamento);

/// <summary>
/// Dados crus para calcular os encargos de um título do
/// vendedor numa data (tarefa 2.2): valor, vencimento, status,
/// percentuais vigentes do contrato e lançamentos já gravados.
/// É a entrada da função pura de domínio — a baixa decompõe o
/// valor recebido sobre a composição da data da baixa, não a
/// de hoje. Título de outro vendedor devolve null.
/// </summary>
public sealed record DadosEncargosTituloResult(
    Guid TituloId,
    Guid ContratoId,
    int Numero,
    long ValorCentavos,
    DateTime Vencimento,
    string Status,
    decimal MultaPercentual,
    decimal JurosMensalPercentual,
    IReadOnlyList<LancamentoEncargos> Lancamentos);

/// <summary>
/// Régua de inadimplência do contrato calculada na leitura
/// (tarefa 2.1, decisões E1/E7): estágio 0 a 5, dias de atraso,
/// título que manda, próximo marco e os prazos vigentes que
/// produziram o cálculo — mudar prazo no contrato recalcula na
/// consulta seguinte, sem editar a licença. DataReferencia é o
/// "hoje" em America/Sao_Paulo usado no cálculo.
/// </summary>
public sealed record ReguaContratoResult(
    Guid ContratoId,
    string StatusContrato,
    DateTime DataReferencia,
    int Estagio,
    string StatusFinanceiro,
    int DiasAtraso,
    Guid? TituloQueMandaId,
    DateTime? VencimentoTituloQueManda,
    long? SaldoTituloQueMandaCentavos,
    DateTime? ProximoMarcoEm,
    int? ProximoEstagio,
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias,
    int DiasAteCancelamento,
    string ModoAplicacaoEstagios,
    bool AdiarEfeitoFimSemana,
    long MultaTituloQueMandaCentavos = 0,
    long JurosTituloQueMandaCentavos = 0,
    long TotalDevidoTituloQueMandaCentavos = 0,
    // Estágio aplicado e confirmação (tarefa 2.6, E1/E2/E7):
    // Estagio acima é o calculado; o aplicado é o efeito que já
    // vale. AguardandoConfirmacao = estágio duro calculado sem
    // clique do vendedor (modo manual, ou o 5 em qualquer modo).
    int EstagioAplicado = 0,
    string StatusFinanceiroAplicado = "a_vencer",
    bool AguardandoConfirmacao = false,
    DateTime? EfeitoAdiadoAte = null,
    int? EstagioConfirmado = null,
    DateTime? ConfirmadoEm = null,
    string? ConfirmacaoMotivo = null,
    decimal MultaPercentual = 0,
    decimal JurosMensalPercentual = 0,
    long? DevolucaoProporcionalCentavos = null,
    // Desde quando o estágio calculado atual vale (vencimento
    // do título que manda + limiar do estágio).
    DateTime? EstagioCalculadoDesde = null);

/// <summary>
/// Contrato na lista de inadimplência do vendedor (tarefa 2.6):
/// estágio calculado e aplicado, dias de atraso, devido com
/// encargos abertos de todos os títulos vencidos, próximo marco
/// e o selo de aguardando confirmação quando calculado difere
/// do aplicado por falta de clique (decisões E1/E2).
/// </summary>
public sealed record InadimplenciaItemResult(
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    string StatusContrato,
    string ModoAplicacaoEstagios,
    int EstagioCalculado,
    string StatusFinanceiroCalculado,
    int EstagioAplicado,
    string StatusFinanceiroAplicado,
    bool AguardandoConfirmacao,
    DateTime? EfeitoAdiadoAte,
    int DiasAtraso,
    DateTime? VencimentoTituloQueManda,
    DateTime? EstagioCalculadoDesde,
    long SaldoPrincipalCentavos,
    long MultaCentavos,
    long JurosCentavos,
    long TotalDevidoCentavos,
    DateTime? ProximoMarcoEm,
    int? ProximoEstagio,
    // Último aviso automático e dados de envio (tarefa
    // 3.3, decisão F7): falha/supressão visíveis na tela
    // para o vendedor cobrar pelo canal dele; e-mail de
    // cobrança corrigível e opt-out do cliente final.
    string? UltimoAvisoMarco = null,
    string? UltimoAvisoResultado = null,
    string? UltimoAvisoMotivo = null,
    DateTime? UltimoAvisoEm = null,
    Guid? ClienteFinalId = null,
    string? EmailCobranca = null,
    bool AvisosOptOut = false);

/// <summary>
/// Dados crus para o cancelamento confirmado (tarefa 2.6,
/// decisão E5): política de devolução do contrato, horizonte
/// contratado e principal já baixado, para a plataforma
/// calcular e registrar a devolução proporcional a acertar.
/// </summary>
public sealed record DadosCancelamentoResult(
    string Tipo,
    string? Periodicidade,
    int? NumeroParcelas,
    DateTime DataInicio,
    string? PoliticaDevolucao,
    long TotalPagoPrincipalCentavos);

/// <summary>
/// Resultado de registrar uma renegociação (tarefa 2.7,
/// decisão E4): título original já marcado renegociado (nunca
/// apagado nem baixado), título(s) do acordo gerado(s) ligado(s)
/// a ele, a composição fechada no ato (principal, multa, juros,
/// encargos incorporados e perdoados) e o estágio calculado
/// logo depois do registro — normal na hora quando o título
/// renegociado era o que mandava; se outro título vencido
/// continua segurando a régua (ambiguidade A4), o estágio
/// resultante vem aqui para a tela avisar, sem fingir
/// normalização. A vigência não anda no registro: só na
/// quitação do acordo. ConfirmacaoEncerradaEstagio diz o
/// estágio duro confirmado que a renegociação encerrou, quando
/// houve (spec seção 4.2).
/// </summary>
public sealed record RenegociacaoRegistradaResult(
    TituloResult TituloOriginal,
    IReadOnlyList<TituloResult> TitulosAcordo,
    string Forma,
    long SaldoPrincipalCentavos,
    long MultaCentavos,
    long JurosCentavos,
    long EncargosIncorporadosCentavos,
    long ValorPerdoadoCentavos,
    long ValorRenegociadoCentavos,
    long ValorPeriodoSeguinteCentavos,
    int EstagioCalculadoApos,
    string StatusFinanceiroApos,
    int? ConfirmacaoEncerradaEstagio);

/// <summary>
/// Fatura de cobrança gerada a partir do título (Fase 3,
/// tarefa 3.4, decisões F4/F5): fotografia imutável da
/// emissão — emissor, cliente final, item (quantidade x
/// preço unitário x meses, desconto), período,
/// vencimento, valor e a regra declarada de multa/juros
/// (o cálculo do total com encargos é na hora do
/// pagamento, F4). Numero é mês/ano/documento do
/// vendedor/sequência contínua, ex.
/// 02/2027/12345678000190/00042; o mês/ano é o da
/// competência do título. Status é derivado na leitura
/// (a_vencer, vencida, paga, renegociada, cancelada),
/// nunca gravado: renegociação gera substituta com
/// número novo ligada por FaturaOrigemId e a original
/// passa a constar renegociada, substituída pela nova
/// (SubstituidaPorNumero, a primeira quando o acordo é
/// parcelado). PrimeiroEnvioEm (tarefa 3.5) é o
/// primeiro envio registrado — aviso automático ou
/// reenvio manual — e marca a passagem de emitida
/// para enviada sem gravar status (spec 3.5). O PDF
/// gerado sob demanda é a entrega (F4/F6), sem link.
/// </summary>
public sealed record FaturaResult(
    Guid Id,
    Guid ContratoId,
    Guid TituloId,
    Guid? ClienteFinalId,
    Guid? FaturaOrigemId,
    string? FaturaOrigemNumero,
    Guid? SubstituidaPorId,
    string? SubstituidaPorNumero,
    int QuantidadeSubstitutas,
    long Sequencia,
    string Numero,
    int CompetenciaMes,
    int CompetenciaAno,
    string EmissorNome,
    string EmissorDocumento,
    int? EmissorTipoInscricao,
    string? EmissorEmail,
    string ClienteFinalNome,
    string? ClienteFinalDocumento,
    string? ClienteFinalEmail,
    string ItemDescricao,
    int TituloNumero,
    string TituloTipo,
    int? Quantidade,
    long? PrecoUnitarioCentavos,
    int? Meses,
    decimal? DescontoPercentual,
    long ValorCentavos,
    long SaldoCentavos,
    DateTime? PeriodoInicio,
    DateTime? PeriodoFim,
    DateTime Vencimento,
    decimal MultaPercentual,
    decimal JurosMensalPercentual,
    string Status,
    string TituloStatus,
    DateTime EmitidoEm,
    DateTime? PrimeiroEnvioEm = null,
    // Referência do documento fiscal do vendedor
    // (tarefa 3.6): tipo + número/chave registrados
    // depois da emissão; nulos = não informada, nada
    // inventado. É o único campo que muda na fatura.
    string? ReferenciaFiscalTipo = null,
    string? ReferenciaFiscalNumero = null,
    DateTime? ReferenciaFiscalAtualizadaEm = null,
    // Cobrança Pix da fatura (Fase 4, tarefa 4.3):
    // estado, ambiente, valor, validade e última
    // falha, para a tela mostrar — sem copia-e-cola
    // nem credencial. Nulos = sem cobrança (sem
    // credencial ativa, fatura sai sem Pix, G2).
    string? PixEstado = null,
    string? PixAmbiente = null,
    long? PixValorCentavos = null,
    DateTime? PixValidadeAte = null,
    string? PixUltimoErro = null);

/// <summary>
/// Estado da credencial de um ambiente para a tela
/// Provedor Pix (Fase 4, tarefa 4.2, decisões G3/G7):
/// só estado e datas — o valor do token e do segredo
/// nunca sai do banco, nem para o Administrador que
/// cadastrou.
/// </summary>
public sealed record CredencialAmbienteResult(
    string Ambiente,
    bool Configurada,
    DateTime? CadastradaEm,
    DateTime? AtualizadaEm,
    DateTime? ConexaoTestadaEm);

/// <summary>
/// Estado do provedor Pix do vendedor: ambiente ativo
/// (um só, G7; nulo = nunca configurou — fatura sai
/// sem Pix e a baixa é manual), credencial de cada
/// ambiente e último webhook recebido (quem grava é
/// o endpoint da tarefa 4.4; a tela já mostra para o
/// erro de URL no painel do provedor aparecer, A4).
/// </summary>
public sealed record ProvedorPixStatusResult(
    string Provedor,
    string? AmbienteAtivo,
    IReadOnlyList<CredencialAmbienteResult> Credenciais,
    DateTime? UltimoWebhookEm);

/// <summary>
/// Item da fila de conciliação manual (Fase 4, tarefa
/// 4.7, decisões G5/G6): divergência que a baixa
/// automática não resolveu sozinha — valor menor/maior
/// além da tolerância de R$ 1,00, duplicado, Pix de
/// título cancelado/renegociado/já baixado, ambiente
/// trocado — ou o estorno já revertido automaticamente
/// (estado revertida_automaticamente, só para o
/// vendedor ver). AcoesPossiveis lista o que a tela
/// pode oferecer neste item; item resolvido sai da
/// fila de pendentes e continua no histórico com
/// resolução, motivo e data. Dinheiro recebido nunca
/// some da tela sem resolução registrada.
/// </summary>
public sealed record ItemFilaConciliacaoResult(
    Guid Id,
    Guid ContratoId,
    Guid TituloId,
    int TituloNumero,
    string ClienteNome,
    string? AplicativoTitulo,
    string Motivo,
    string Estado,
    string Ambiente,
    long? ValorEsperadoCentavos,
    long? ValorPagoCentavos,
    string? IdTransacaoProvedor,
    DateTime CriadoEm,
    string? Resolucao,
    string? ResolucaoMotivo,
    DateTime? ResolvidoEm,
    IReadOnlyList<string> AcoesPossiveis,
    Guid? BaixaId = null);

/// <summary>
/// Crédito registrado na resolução da fila (tarefa
/// 4.7, ponto A6 da spec): fica no contrato e abate o
/// próximo título quando ele nascer — não vira
/// conta-corrente do cliente final nem saldo livre
/// para qualquer título/contrato. Excedente acima do
/// próximo título continua pendente no mesmo contrato
/// para o título seguinte.
/// </summary>
public sealed record CreditoContratoResult(
    Guid Id,
    Guid ContratoId,
    Guid FilaConciliacaoId,
    long ValorCentavos,
    long ValorAplicadoCentavos,
    string Estado,
    string? IdTransacaoProvedor);

/// <summary>
/// Quebra da receita prevista de um mês por periodicidade
/// e tipo de contagem (Fase 5, tarefa 5.1, decisão H1):
/// previsto é a projeção das renovações dos contratos
/// ativos e pagantes que caem no mês; faturado é a soma
/// dos títulos reais com vencimento no mês. As duas
/// colunas nunca se misturam. Periodicidade
/// "compra_unica" só aparece no faturado (compra única
/// não renova, não projeta). TipoContagem é "usuario"
/// (assentos) ou "instalacao" (instalações).
/// </summary>
public sealed record QuebraReceitaResult(
    string Periodicidade,
    string TipoContagem,
    long PrevistoCentavos,
    long FaturadoCentavos,
    int QuantidadeRenovacoes,
    int QuantidadeTitulosFaturados);

/// <summary>
/// Um mês do painel de receita prevista (tarefa 5.1):
/// Mes é o primeiro dia do mês; os totais são a soma
/// das quebras, sem número digitado.
/// </summary>
public sealed record MesReceitaPrevistaResult(
    DateTime Mes,
    long PrevistoCentavos,
    long FaturadoCentavos,
    IReadOnlyList<QuebraReceitaResult> Quebras);

/// <summary>
/// Painel de receita prevista do vendedor (Fase 5,
/// tarefa 5.1, decisões H1 e leituras A1 a A3): mês
/// corrente e os próximos 11 meses, previsto
/// (projeção dos contratos) e já faturado (títulos
/// reais) em colunas separadas. CreditoPendenteCentavos
/// é o crédito registrado nos contratos que ainda vai
/// abater título futuro (A6 da Fase 4): informação
/// separada, fora do previsto e sem reduzir o
/// faturado (leitura A3) — crédito não é receita nova.
/// </summary>
public sealed record ReceitaPrevistaResult(
    DateTime DataReferencia,
    IReadOnlyList<MesReceitaPrevistaResult> Meses,
    long CreditoPendenteCentavos);

/// <summary>
/// Dados crus de um contrato de assinatura para a
/// projeção da receita prevista (tarefa 5.1): valor do
/// período já calculado no servidor (D4: quantidade x
/// preço unitário x periodicidade, menos desconto),
/// prazos vigentes da régua, confirmação ativa e
/// títulos abertos com saldo — a entrada do cálculo
/// puro de estágio (E1) que decide quem projeta
/// (leitura A2). Prazos nulos = contrato sem régua
/// gravada; o handler não projeta sem provar o
/// estágio, nunca inventa prazo.
/// </summary>
public sealed record DadosContratoReceitaResult(
    Guid ContratoId,
    string? Periodicidade,
    string TipoContagem,
    long ValorPeriodoCentavos,
    DateTime DataInicio,
    int DiaVencimento,
    int PeriodoTesteDias,
    string Status,
    string ModoAplicacaoEstagios,
    bool AdiarEfeitoFimSemana,
    int? DiasCarencia,
    int? DiasAteRestrito,
    int? DiasAteSuspensao,
    int? PrazoXDias,
    int? DiasAteCancelamento,
    int? EstagioConfirmado,
    IReadOnlyList<TituloAbertoRegua> TitulosAbertos,
    // Troca de periodicidade (tarefa 5.6, H7): termos
    // pendentes que valem do próximo período, cobertura
    // de títulos já gerados (a virada é o dia seguinte
    // ao fim da cobertura) e, depois de aplicada, a
    // âncora do ciclo novo com os termos do ciclo
    // anterior — a projeção anda em duas fases e nunca
    // reescreve o mês do título já gerado.
    int QuantidadeContratada = 1,
    int? QuantidadePendente = null,
    string? PeriodicidadePendente = null,
    long? PrecoUnitarioPendenteCentavos = null,
    decimal? DescontoPendentePercentual = null,
    DateTime? CoberturaFim = null,
    DateTime? InicioCicloAtual = null,
    string? PeriodicidadeAnterior = null,
    long? ValorPeriodoAnteriorCentavos = null,
    DateTime? InicioCicloAnterior = null);

/// <summary>
/// Título real que compõe a coluna já faturado
/// (tarefa 5.1, H1): vencimento dentro do horizonte,
/// status aberto ou baixado — título cancelado não
/// faturou e o renegociado foi substituído pelos
/// títulos do acordo, que contam no lugar dele.
/// Periodicidade nula (compra única) vem como
/// "compra_unica" para a quebra somar o total.
/// </summary>
public sealed record TituloFaturadoReceitaResult(
    DateTime Vencimento,
    string Periodicidade,
    string TipoContagem,
    long ValorCentavos);

/// <summary>
/// Leitura completa da receita prevista (tarefa 5.1):
/// contratos de assinatura do vendedor, títulos reais
/// do horizonte e crédito pendente dos contratos.
/// Tenant-scoped pelo idCliente do JWT.
/// </summary>
public sealed record DadosReceitaPrevistaResult(
    IReadOnlyList<DadosContratoReceitaResult> Contratos,
    IReadOnlyList<TituloFaturadoReceitaResult> TitulosFaturados,
    long CreditoPendenteCentavos);

/// <summary>
/// Contrato listado numa faixa ou num estágio da
/// carteira vencida (Fase 5, tarefa 5.2, decisão H4):
/// saldo de PRINCIPAL que falta (baixa parcial já
/// abateu), multa/juros abertos separados e total
/// devido, como no Resumo da Fase 1. DiasAtraso é o do
/// título mais atrasado do contrato naquele
/// agrupamento; contrato com título em mais de uma
/// faixa aparece em cada uma com o saldo daquela faixa.
/// Cancelado marca o contrato cancelado com saldo em
/// aberto, que continua na carteira. Estágio calculado
/// é o da régua na leitura (decisão E1); o aplicado é o
/// efeito que já vale (E2), com o selo de aguardando
/// confirmação quando o estágio duro calculado ainda
/// espera o clique do vendedor. Estágio nulo = contrato
/// sem régua gravada, sem estágio inventado.
/// </summary>
public sealed record ContratoCarteiraVencidaResult(
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    string StatusContrato,
    bool Cancelado,
    long SaldoCentavos,
    long MultaCentavos,
    long JurosCentavos,
    long TotalDevidoCentavos,
    int DiasAtraso,
    DateTime VencimentoMaisAntigo,
    int QuantidadeTitulos,
    int? EstagioCalculado,
    string? StatusFinanceiroCalculado,
    int? EstagioAplicado,
    string? StatusFinanceiroAplicado,
    bool AguardandoConfirmacao);

/// <summary>
/// Uma faixa de atraso da carteira vencida (tarefa 5.2,
/// decisão H4): 1 a 15, 16 a 30, 31 a 60 ou mais de 60
/// dias (DiasMaximo nulo na última), somando o saldo de
/// principal dos títulos vencidos nela, com encargos
/// abertos separados e os contratos que a compõem. As
/// quatro faixas sempre aparecem, mesmo zeradas.
/// </summary>
public sealed record FaixaCarteiraVencidaResult(
    string Codigo,
    string Rotulo,
    int DiasMinimo,
    int? DiasMaximo,
    long TotalSaldoCentavos,
    long MultaCentavos,
    long JurosCentavos,
    long TotalDevidoCentavos,
    int QuantidadeTitulos,
    IReadOnlyList<ContratoCarteiraVencidaResult> Contratos);

/// <summary>
/// A mesma carteira vencida agrupada pelo estágio
/// calculado da régua de inadimplência (tarefa 5.2):
/// estágios 1 a 5 sempre aparecem, mesmo zerados;
/// estágio 0 (contrato encerrado com saldo) e o grupo
/// "sem_regua" (contrato sem régua gravada) só aparecem
/// quando existem. Cada contrato entra uma vez, com o
/// saldo vencido inteiro, e a soma dos estágios é o
/// mesmo total das faixas.
/// </summary>
public sealed record EstagioCarteiraVencidaResult(
    int? Estagio,
    string Codigo,
    string Rotulo,
    long TotalSaldoCentavos,
    long MultaCentavos,
    long JurosCentavos,
    long TotalDevidoCentavos,
    int QuantidadeTitulos,
    IReadOnlyList<ContratoCarteiraVencidaResult> Contratos);

/// <summary>
/// Carteira vencida do vendedor (Fase 5, tarefa 5.2,
/// decisão H4): total vencido em saldo de principal —
/// o mesmo número do Resumo da Fase 1, da mesma fonte —
/// com multa/juros abertos e total devido separados,
/// quebrado por faixa de atraso e por estágio da régua,
/// cada agrupamento listando os contratos. Nenhum
/// número digitado: baixar, renegociar ou cancelar muda
/// a próxima leitura.
/// </summary>
public sealed record CarteiraVencidaResult(
    DateTime DataReferencia,
    long TotalSaldoCentavos,
    long MultaCentavos,
    long JurosCentavos,
    long TotalDevidoCentavos,
    int QuantidadeTitulos,
    int QuantidadeContratos,
    IReadOnlyList<FaixaCarteiraVencidaResult> Faixas,
    IReadOnlyList<EstagioCarteiraVencidaResult> Estagios);

/// <summary>
/// Título vencido com saldo, dado cru da carteira
/// vencida (tarefa 5.2): composição aberta já calculada
/// na leitura (saldo de principal, multa, juros e total
/// devido, decisão E3 — a mesma conta do Resumo) e os
/// prazos vigentes da régua do contrato, modo de
/// aplicação, adiamento e confirmação ativa, para o
/// handler derivar o estágio calculado/aplicado sem
/// inventar prazo. Prazos nulos = contrato sem régua
/// gravada. Título renegociado não vem: quem conta é o
/// título do acordo.
/// </summary>
public sealed record TituloVencidoCarteiraResult(
    Guid TituloId,
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    string StatusContrato,
    int Numero,
    DateTime Vencimento,
    long SaldoCentavos,
    long MultaCentavos,
    long JurosCentavos,
    long TotalDevidoCentavos,
    string ModoAplicacaoEstagios,
    bool AdiarEfeitoFimSemana,
    int? DiasCarencia,
    int? DiasAteRestrito,
    int? DiasAteSuspensao,
    int? PrazoXDias,
    int? DiasAteCancelamento,
    int? EstagioConfirmado);

/// <summary>
/// Leitura completa da carteira vencida (tarefa 5.2):
/// títulos abertos vencidos com saldo do vendedor.
/// Tenant-scoped pelo idCliente do JWT.
/// </summary>
public sealed record DadosCarteiraVencidaResult(
    IReadOnlyList<TituloVencidoCarteiraResult> Titulos);

/// <summary>
/// Um mês da taxa de recuperação (Fase 5, tarefa 5.3,
/// decisão H3): a coorte é a dos títulos que venceram
/// no mês — ValorVencidoCentavos é o valor de face
/// deles e QuantidadeTitulos é quantos são. Resolvido
/// é o que baixou por inteiro ou renegociou em até 30
/// dias de cada vencimento; baixa parcial não resolve
/// e resolução no dia 31 não conta. As duas taxas vão
/// visíveis, por valor e por quantidade, em percentual
/// com duas casas; mês sem título vencido não tem taxa
/// (nula, não zero). EmApuracao marca o mês cuja
/// janela de 30 dias do último dia ainda não fechou
/// (leitura A4): os números aparecem, mas ainda podem
/// subir. Mes é o primeiro dia do mês.
/// </summary>
public sealed record MesTaxaRecuperacaoResult(
    DateTime Mes,
    bool EmApuracao,
    long ValorVencidoCentavos,
    long ValorResolvidoCentavos,
    int QuantidadeTitulos,
    int QuantidadeResolvidos,
    decimal? TaxaValorPercentual,
    decimal? TaxaQuantidadePercentual);

/// <summary>
/// Contrato que renova nos próximos 60 dias (Fase 5,
/// tarefa 5.3, decisão H6), ordenado pela data da
/// renovação — a próxima virada de ciclo a partir do
/// início do contrato, a mesma conta da projeção da
/// receita prevista (5.1). DestaqueAnual marca o
/// contrato anual, dinheiro grande e decisão do
/// cliente. Suspenso marca o contrato no estágio 4
/// aplicado da régua (o efeito que já vale na
/// licença), que continua na lista porque ainda é
/// contrato vivo; cancelado e encerrado não aparecem.
/// </summary>
public sealed record RenovacaoContratoResult(
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    string Periodicidade,
    DateTime DataRenovacao,
    int DiasAteRenovacao,
    long ValorPeriodoCentavos,
    string StatusContrato,
    bool DestaqueAnual,
    bool Suspenso);

/// <summary>
/// Painel da taxa de recuperação e renovações do
/// vendedor (Fase 5, tarefa 5.3, decisões H3 e H6):
/// últimos 6 meses de coorte por vencimento, mês mais
/// recente primeiro, com a taxa por valor e por
/// quantidade de cada um, e os contratos que renovam
/// nos próximos 60 dias com os anuais em destaque.
/// Nenhum número digitado: baixar, renegociar ou
/// cancelar muda a próxima leitura.
/// </summary>
public sealed record TaxaRecuperacaoResult(
    DateTime DataReferencia,
    IReadOnlyList<MesTaxaRecuperacaoResult> Meses,
    IReadOnlyList<RenovacaoContratoResult> Renovacoes,
    int QuantidadeRenovacoes,
    long ValorRenovacoesCentavos);

/// <summary>
/// Contrato sugerido para cancelamento (Fase 5, tarefa
/// 5.5, decisão H5): o título aberto mais antigo com
/// saldo cruzou o prazo de cancelamento do contrato
/// (padrão de 90 dias de atraso, decisão E5 — aos 90
/// dias já sugere, como a régua calcula o estágio 5
/// desde a Fase 2), o estágio aplicado continua no
/// máximo suspenso (4) e nada cancela sozinho: cancelar
/// exige clique e motivo do vendedor, pelo caminho de
/// confirmação já existente (tarefa 2.6). DiasAtraso e
/// VencimentoMaisAntigo são do título que manda;
/// SaldoVencidoCentavos é o principal vencido que
/// falta, com multa/juros abertos separados, e
/// SaldoTotalAbertoCentavos é todo o principal em
/// aberto do contrato, incluindo título ainda a
/// vencer — o vendedor decide vendo o total que falta,
/// não só o título velho. SugeridoDesde é o dia em que
/// o prazo foi cruzado. Quitar ou renegociar tira o
/// contrato da lista na leitura seguinte: sugestão é
/// leitura calculada, não registro gravado.
/// </summary>
public sealed record SugestaoCancelamentoResult(
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    string StatusContrato,
    int DiasAtraso,
    int DiasAteCancelamento,
    DateTime VencimentoMaisAntigo,
    DateTime SugeridoDesde,
    int EstagioCalculado,
    string StatusFinanceiroCalculado,
    int EstagioAplicado,
    string StatusFinanceiroAplicado,
    bool AguardandoConfirmacao,
    long SaldoVencidoCentavos,
    long MultaCentavos,
    long JurosCentavos,
    long TotalVencidoCentavos,
    long SaldoTotalAbertoCentavos,
    long TotalDevidoCentavos,
    int QuantidadeTitulosAbertos);

/// <summary>
/// Título da coorte da taxa de recuperação, dado cru
/// (tarefa 5.3): valor de face, vencimento e status,
/// os lançamentos de baixa/estorno na decomposição da
/// E3 (principal com sinal, estorno negativo) para o
/// handler achar a data em que o saldo zerou, e a data
/// em que o acordo da renegociação nasceu quando o
/// título está renegociado (nula nos demais). Título
/// cancelado não vem: cancelado não é cobrança que a
/// régua recupera.
/// </summary>
public sealed record TituloCoorteTaxaResult(
    Guid TituloId,
    Guid ContratoId,
    DateTime Vencimento,
    long ValorCentavos,
    string Status,
    DateTime? DataRenegociacao,
    IReadOnlyList<LancamentoEncargos> Lancamentos);

/// <summary>
/// Dados crus de um contrato de assinatura para a
/// lista de renovações (tarefa 5.3): periodicidade,
/// valor do período já calculado no servidor (D4),
/// início (de onde a virada de ciclo anda, como na
/// projeção da 5.1), prazos vigentes da régua,
/// confirmação ativa e títulos abertos com saldo — a
/// entrada do cálculo puro de estágio (E1/E2) que
/// marca o suspenso. Prazos nulos = contrato sem régua
/// gravada; o handler não inventa estágio.
/// </summary>
public sealed record DadosContratoRenovacaoResult(
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    string? Periodicidade,
    long ValorPeriodoCentavos,
    DateTime DataInicio,
    string Status,
    string ModoAplicacaoEstagios,
    bool AdiarEfeitoFimSemana,
    int? DiasCarencia,
    int? DiasAteRestrito,
    int? DiasAteSuspensao,
    int? PrazoXDias,
    int? DiasAteCancelamento,
    int? EstagioConfirmado,
    IReadOnlyList<TituloAbertoRegua> TitulosAbertos,
    // Troca de periodicidade (tarefa 5.6, H7): com
    // troca pendente, a próxima renovação é a virada
    // (dia seguinte ao fim da cobertura de títulos já
    // gerados) já nos termos novos; aplicada, os
    // ciclos andam da âncora do ciclo vigente.
    int QuantidadeContratada = 1,
    int? QuantidadePendente = null,
    string? PeriodicidadePendente = null,
    long? PrecoUnitarioPendenteCentavos = null,
    decimal? DescontoPendentePercentual = null,
    DateTime? CoberturaFim = null,
    DateTime? InicioCicloAtual = null);

/// <summary>
/// Leitura completa da taxa de recuperação e
/// renovações (tarefa 5.3): títulos da coorte dos
/// últimos meses com os lançamentos deles e contratos
/// de assinatura do vendedor. Tenant-scoped pelo
/// idCliente do JWT.
/// </summary>
public sealed record DadosTaxaRecuperacaoResult(
    IReadOnlyList<TituloCoorteTaxaResult> Titulos,
    IReadOnlyList<DadosContratoRenovacaoResult> Contratos);

/// <summary>
/// Contrato mensal do vendedor na lista de migração de
/// periodicidade (Fase 5, tarefa 5.6, decisão H7 e
/// leitura A5): elegível é o mensal ativo, em dia (sem
/// título vencido com saldo) e com pelo menos um
/// período pago, fora do período de teste — campanha é
/// para cliente bom. Quem não é elegível só aparece
/// quando o vendedor pede para incluir os inelegíveis,
/// com os motivos ao lado, e ele inclui ou exclui
/// contratos da seleção antes de aplicar; a plataforma
/// não envia campanha nenhuma. Os valores da troca
/// vão abertos: preço unitário mensal atual, desconto
/// atual, valor do período atual e equivalente mensal;
/// com troca já registrada, os termos pendentes e o
/// valor do período seguinte calculado no servidor
/// (D4). ProximoPeriodoInicio é o dia seguinte ao fim
/// da cobertura de títulos já gerados — é nele que a
/// troca entra, nunca sobre título já gerado.
/// </summary>
public sealed record ContratoElegivelMigracaoResult(
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    string? TipoContagem,
    int QuantidadeContratada,
    int? QuantidadePendente,
    string PeriodicidadeAtual,
    long PrecoUnitarioAtualCentavos,
    decimal DescontoAtualPercentual,
    long ValorPeriodoAtualCentavos,
    long EquivalenteMensalAtualCentavos,
    DateTime DataInicio,
    DateTime? ProximoPeriodoInicio,
    int PeriodosPagos,
    bool Elegivel,
    IReadOnlyList<string> MotivosInelegibilidade,
    string? PeriodicidadePendente,
    long? PrecoUnitarioPendenteCentavos,
    decimal? DescontoPendentePercentual,
    long? ValorPeriodoSeguinteCentavos);

/// <summary>
/// Dados crus de um contrato mensal para a lista de
/// migração (tarefa 5.6): termos vigentes e pendentes,
/// cobertura de títulos já gerados, períodos pagos,
/// título vencido com saldo e fim do teste — a
/// elegibilidade da leitura A5 é cálculo puro do
/// handler sobre estes dados, sem número digitado.
/// </summary>
public sealed record DadosContratoMigracaoResult(
    Guid ContratoId,
    string ClienteNome,
    string? AplicativoTitulo,
    string? TipoContagem,
    int QuantidadeContratada,
    int? QuantidadePendente,
    string PeriodicidadeAtual,
    long PrecoUnitarioAtualCentavos,
    decimal DescontoAtualPercentual,
    long ValorPeriodoAtualCentavos,
    DateTime DataInicio,
    int PeriodoTesteDias,
    DateTime? CoberturaFim,
    int PeriodosPagos,
    bool TemTituloVencido,
    string? PeriodicidadePendente,
    long? PrecoUnitarioPendenteCentavos,
    decimal? DescontoPendentePercentual);

/// <summary>
/// Troca de periodicidade registrada pelo vendedor
/// (tarefa 5.6, H7): vale só do período seguinte —
/// o título já gerado continua como nasceu e a troca
/// entra quando o próximo título é gerado, com o novo
/// preço no próprio contrato e trilha do valor antigo,
/// do novo e do motivo "migração de periodicidade"
/// (leitura A6). ProximoPeriodoInicio é a virada
/// prevista pela cobertura atual de títulos.
/// </summary>
public sealed record MigracaoPeriodicidadeRegistradaResult(
    Guid ContratoId,
    string PeriodicidadeAtual,
    string PeriodicidadeNova,
    long ValorPeriodoAtualCentavos,
    long ValorPeriodoSeguinteCentavos,
    DateTime? ProximoPeriodoInicio);
