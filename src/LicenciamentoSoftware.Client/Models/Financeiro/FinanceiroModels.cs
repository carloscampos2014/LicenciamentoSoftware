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
    int PrazoXDias,
    int DiasAteCancelamento = 90,
    decimal MultaPercentual = 2,
    decimal JurosMensalPercentual = 1);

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
    int? QuantidadePendente = null,
    string? ModoAplicacaoEstagios = null,
    bool AdiarEfeitoFimSemana = false,
    int? ReguaDiasAteCancelamento = null,
    decimal? ReguaMultaPercentual = null,
    decimal? ReguaJurosMensalPercentual = null,
    long? DevolucaoProporcionalCentavos = null,
    int AntecedenciaGeracaoDias = 10,
    string? PeriodicidadePendente = null,
    long? PrecoUnitarioPendenteCentavos = null,
    decimal? DescontoPendentePercentual = null,
    DateTime? InicioCicloAtual = null);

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
    ReguaEscolhaRequest? Regua = null,
    string? ModoAplicacaoEstagios = null,
    bool? AdiarEfeitoFimSemana = null,
    int? AntecedenciaGeracaoDias = null);

public sealed record ReguaEscolhaRequest(
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias,
    int? DiasAteCancelamento = null,
    decimal? MultaPercentual = null,
    decimal? JurosMensalPercentual = null);

/// <summary>
/// Régua do contrato (tarefas 2.1/2.6): estágio calculado e
/// aplicado, prazos vigentes, encargos do título que manda e
/// confirmação ativa, quando houver.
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
    DateTime? EstagioCalculadoDesde = null);

/// <summary>Contrato na lista de inadimplência (tarefa 2.6).</summary>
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
    // 3.3, decisão F7): falha/supressão visíveis na tela.
    string? UltimoAvisoMarco = null,
    string? UltimoAvisoResultado = null,
    string? UltimoAvisoMotivo = null,
    DateTime? UltimoAvisoEm = null,
    Guid? ClienteFinalId = null,
    string? EmailCobranca = null,
    bool AvisosOptOut = false);

/// <summary>
/// Correção do e-mail de cobrança e opt-out do cliente
/// final (tarefa 3.3, decisão F3).
/// </summary>
public sealed record AtualizarAvisosClienteFinalRequest(
    string? EmailCobranca, bool AvisosOptOut);

public sealed record ClienteFinalAvisosResult(
    Guid ClienteFinalId,
    string? EmailCobranca,
    bool AvisosOptOut);

public sealed record ConfirmarEstagioRequest(int Estagio, string Motivo);

public sealed record ReverterConfirmacaoRequest(string Motivo);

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
    long TotalDevidoCentavos = 0,
    Guid? TituloOrigemId = null,
    Guid? FaturaId = null,
    string? FaturaNumero = null,
    string? FaturaStatus = null);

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
/// Fase 2. Baixa automática do Pix (tarefa 4.5, decisão G5)
/// traz forma "pix_automatico", origem "automatica", o id da
/// transação do provedor e a diferença de tolerância
/// absorvida (até R$ 1,00; zero no exato e no manual).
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

/// <summary>
/// Quebra da receita prevista de um mês por
/// periodicidade e tipo de contagem (Fase 5, tarefa
/// 5.1, H1): previsto é projeção dos contratos, já
/// faturado é título real — colunas separadas.
/// Periodicidade "compra_unica" só no faturado;
/// TipoContagem "usuario" = assentos, "instalacao" =
/// instalações.
/// </summary>
public sealed record QuebraReceitaResult(
    string Periodicidade,
    string TipoContagem,
    long PrevistoCentavos,
    long FaturadoCentavos,
    int QuantidadeRenovacoes,
    int QuantidadeTitulosFaturados);

/// <summary>Um mês do painel de receita prevista (5.1).</summary>
public sealed record MesReceitaPrevistaResult(
    DateTime Mes,
    long PrevistoCentavos,
    long FaturadoCentavos,
    IReadOnlyList<QuebraReceitaResult> Quebras);

/// <summary>
/// Painel de receita prevista (Fase 5, tarefa 5.1):
/// 12 meses a partir do mês corrente, previsto e já
/// faturado separados; crédito pendente dos contratos
/// como informação separada, fora do previsto (A3).
/// </summary>
public sealed record ReceitaPrevistaResult(
    DateTime DataReferencia,
    IReadOnlyList<MesReceitaPrevistaResult> Meses,
    long CreditoPendenteCentavos);

/// <summary>
/// Contrato listado numa faixa ou num estágio da
/// carteira vencida (Fase 5, tarefa 5.2, decisão H4):
/// saldo de principal que falta, encargos abertos
/// separados, dias de atraso do título mais atrasado do
/// agrupamento e estágio calculado/aplicado da régua.
/// Cancelado marca o contrato cancelado com saldo em
/// aberto, que continua na carteira.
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
/// Uma faixa de atraso da carteira vencida (tarefa 5.2):
/// 1 a 15, 16 a 30, 31 a 60 ou mais de 60 dias, somando
/// o saldo que falta, com os contratos que a compõem.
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
/// calculado da régua (tarefa 5.2), listando os
/// contratos de cada estágio.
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
/// o mesmo número do Resumo — quebrado por faixa de
/// atraso e por estágio da régua.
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
/// Um mês da taxa de recuperação (Fase 5, tarefa 5.3,
/// decisão H3): dos títulos que venceram no mês,
/// quanto baixou por inteiro ou renegociou em até 30
/// dias de cada vencimento, por valor e por
/// quantidade. EmApuracao marca o mês cuja janela de
/// 30 dias ainda não fechou (A4); taxa nula é mês sem
/// título vencido.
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
/// tarefa 5.3, decisão H6), ordenado pela data.
/// DestaqueAnual marca o anual; Suspenso marca o
/// estágio 4 aplicado, que continua na lista.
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
/// Painel da taxa de recuperação e renovações (Fase 5,
/// tarefa 5.3, decisões H3 e H6): últimos 6 meses de
/// coorte por vencimento, mês mais recente primeiro,
/// e as renovações dos próximos 60 dias.
/// </summary>
public sealed record TaxaRecuperacaoResult(
    DateTime DataReferencia,
    IReadOnlyList<MesTaxaRecuperacaoResult> Meses,
    IReadOnlyList<RenovacaoContratoResult> Renovacoes,
    int QuantidadeRenovacoes,
    long ValorRenovacoesCentavos);

/// <summary>
/// Contrato sugerido para cancelamento (Fase 5, tarefa
/// 5.5, decisão H5): título aberto mais antigo com
/// saldo além do prazo de cancelamento do contrato
/// (padrão de 90 dias de atraso), estágio aplicado no
/// máximo suspenso e aguardando a decisão do vendedor
/// — nenhum job cancela; cancelar exige clique e
/// motivo do Administrador, pelo caminho de
/// confirmação já existente. Saldo vencido e saldo
/// total em aberto (inclui título a vencer) separados,
/// com multa/juros abertos.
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
/// Contrato mensal na lista de migração de
/// periodicidade (Fase 5, tarefa 5.6, decisão H7,
/// leitura A5): elegível é o mensal ativo, em dia,
/// com pelo menos um período pago e fora do teste;
/// inelegível só aparece quando o vendedor pede,
/// com os motivos. Valores da troca abertos e, com
/// troca já registrada, os termos pendentes e o
/// valor do período seguinte. A plataforma não envia
/// campanha — quem comunica a oferta é o vendedor.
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
/// Troca de periodicidade registrada (tarefa 5.6,
/// H7): vale só do período seguinte, título já
/// gerado não muda.
/// </summary>
public sealed record MigracaoPeriodicidadeRegistradaResult(
    Guid ContratoId,
    string PeriodicidadeAtual,
    string PeriodicidadeNova,
    long ValorPeriodoAtualCentavos,
    long ValorPeriodoSeguinteCentavos,
    DateTime? ProximoPeriodoInicio);

/// <summary>
/// Registro da troca (tarefa 5.6): periodicidade
/// destino, novo preço unitário mensal em centavos e
/// desconto percentual, definidos pelo vendedor.
/// </summary>
public sealed record AplicarMigracaoPeriodicidadeRequest(
    string? PeriodicidadeDestino,
    long PrecoUnitarioNovoCentavos,
    decimal DescontoNovoPercentual = 0);

/// <summary>
/// Renegociação (tarefa 2.7, decisão E4): forma (reagendar,
/// parcelamento, juncao), vencimento escolhido, parcelas e
/// perdão de encargos com motivo. O valor do acordo é
/// calculado no servidor.
/// </summary>
public sealed record RenegociarTituloRequest(
    string Forma,
    DateTime? Vencimento = null,
    int? NumeroParcelas = null,
    long ValorPerdoadoCentavos = 0,
    string? MotivoPerdao = null);

/// <summary>
/// Resultado da renegociação: original renegociado, acordo
/// gerado, composição fechada e estágio resultante — normal
/// no registro, ou o que outro título vencido continua
/// segurando (ambiguidade A4).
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
/// Fatura de cobrança do título (Fase 3, tarefa 3.4):
/// fotografia da emissão, numeração mês/ano/documento
/// do vendedor/sequência contínua e status derivado
/// (a_vencer, vencida, paga, renegociada, cancelada).
/// Substituta aponta a original; a original mostra
/// SubstituidaPorNumero. PrimeiroEnvioEm (tarefa 3.5)
/// marca emitida → enviada; o PDF é baixável e
/// reenviável pela tela, sem link público (F4).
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
    // Referência fiscal do vendedor (tarefa 3.6):
    // tipo + número/chave; nulos = não informada.
    string? ReferenciaFiscalTipo = null,
    string? ReferenciaFiscalNumero = null,
    DateTime? ReferenciaFiscalAtualizadaEm = null,
    // Cobrança Pix da fatura (tarefa 4.3): estado,
    // ambiente, valor, validade e última falha.
    string? PixEstado = null,
    string? PixAmbiente = null,
    long? PixValorCentavos = null,
    DateTime? PixValidadeAte = null,
    string? PixUltimoErro = null);

/// <summary>
/// Registro da referência fiscal na fatura (tarefa
/// 3.6): tipo (NF-e/NFS-e/recibo) + número/chave do
/// documento emitido no sistema do vendedor. Os dois
/// vazios limpam a referência.
/// </summary>
public sealed record RegistrarReferenciaFiscalRequest(
    string? Tipo, string? Numero);

/// <summary>
/// Estado da credencial de um ambiente (tarefa 4.2):
/// só estado e datas — o valor nunca volta da API.
/// </summary>
public sealed record CredencialAmbienteResult(
    string Ambiente,
    bool Configurada,
    DateTime? CadastradaEm,
    DateTime? AtualizadaEm,
    DateTime? ConexaoTestadaEm);

/// <summary>
/// Estado do provedor Pix do vendedor (tarefa 4.2,
/// G3/G7): ambiente ativo um só, credencial por
/// ambiente, último webhook recebido e a URL para
/// cadastrar no painel do provedor.
/// </summary>
public sealed record ProvedorPixResult(
    string Provedor,
    string? AmbienteAtivo,
    IReadOnlyList<CredencialAmbienteResult> Credenciais,
    DateTime? UltimoWebhookEm,
    string WebhookUrl);

/// <summary>
/// Resultado de salvar/testar credencial: estado +
/// resultado do teste de conexão, sem o valor.
/// </summary>
public sealed record CredencialProvedorResult(
    ProvedorPixResult Status,
    bool ConexaoTestada,
    string? ErroConexao);

/// <summary>
/// Credencial colada do painel do provedor (G3).
/// Só entra; nunca é devolvida.
/// </summary>
public sealed record SalvarCredencialProvedorRequest(
    string? AccessToken, string? SegredoWebhook);

/// <summary>Ambiente ativo desejado: teste ou producao (G7).</summary>
public sealed record TrocarAmbienteProvedorRequest(
    string? Ambiente);

/// <summary>
/// Resultado do botão "consultar agora" (tarefa 4.6,
/// G4): estado da cobrança depois da consulta ao
/// provedor, resultado da conciliação e descrição
/// para a tela.
/// </summary>
public sealed record ConsultaPixFaturaResult(
    string EstadoCobranca,
    string Resultado,
    string Descricao);

/// <summary>
/// Item da fila de conciliação manual (tarefa 4.7):
/// dinheiro recebido (ou estornado) que não casou
/// automaticamente com um título. Estado pendente,
/// resolvida ou revertida_automaticamente; Motivo diz
/// por que caiu na fila e AcoesPossiveis lista o que o
/// vendedor pode fazer com ele (a tela só mostra botão
/// para ação da lista). Resolucao/ResolucaoMotivo/
/// ResolvidoEm contam como saiu da fila.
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
    IReadOnlyList<string> AcoesPossiveis);

/// <summary>
/// Resolução manual de item da fila (tarefa 4.7):
/// Acao é uma das AcoesPossiveis do item
/// (vincular_titulo, baixar_parcial,
/// credito_proximo_titulo, devolver, cancelar_baixa,
/// confirmar); TituloId só na vinculação (título
/// aberto do mesmo contrato); Motivo obrigatório,
/// vai para a trilha. A plataforma nunca movimenta
/// dinheiro: devolver é só o registro — a devolução
/// em si é na conta do vendedor no provedor.
/// </summary>
public sealed record ResolverConciliacaoRequest(
    string Acao, Guid? TituloId, string Motivo);
