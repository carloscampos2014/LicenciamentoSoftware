using LicenciamentoSoftware.Domain.ValueObjects;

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
    int? QuantidadePendente = null);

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

/// <summary>
/// Lançamento de baixa ou estorno de um título (tarefa 1.4,
/// decisão D5). Imutável: correção é um novo lançamento de
/// estorno (valor negativo, EstornoDeId apontando a baixa
/// original), nunca edição. Origem "manual" nesta fase — webhook
/// é a Fase 4.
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
    DateTime CriadoEm);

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
/// dos SALDOS dos títulos abertos cuja data de vencimento cai na
/// faixa — baixa parcial já abateu, título baixado/cancelado não
/// entra. Inicio/Fim delimitam a faixa (null = aberta naquele
/// lado: vencidos não têm início). Sem encargos nesta fase —
/// multa e juros são a Fase 2, o resumo não finge valor atualizado.
/// </summary>
public sealed record FaixaResumoResult(
    long TotalCentavos,
    int QuantidadeTitulos,
    DateTime? Inicio,
    DateTime? Fim);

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
    IReadOnlyList<TituloAbertoRegua> TitulosAbertos);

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
    bool AdiarEfeitoFimSemana);
