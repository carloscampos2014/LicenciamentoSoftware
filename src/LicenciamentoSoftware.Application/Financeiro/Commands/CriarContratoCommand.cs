namespace LicenciamentoSoftware.Application.Financeiro.Commands;

/// <summary>
/// Prazos da régua escolhidos pelo vendedor no cadastro (decisão 0.1).
/// Nulo = usar a sugestão proporcional semeada como padrão global.
/// </summary>
public sealed record ReguaEscolha(
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias,
    // Escolhas da Fase 2 (tarefa 2.6): cancelamento (E5) e
    // encargos (E3). Nulo = sugestão global semeada (90 dias,
    // multa 2%, juros 1% ao mês); zero desliga o encargo.
    int? DiasAteCancelamento = null,
    decimal? MultaPercentual = null,
    decimal? JurosMensalPercentual = null);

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
    ReguaEscolha? Regua,
    // Aplicação dos estágios duros (E2) e adiamento de fim de
    // semana (E7), escolhas do vendedor no cadastro (tarefa
    // 2.6). Nulo = sugestão pré-selecionada: manual com
    // confirmação e adiamento desligado.
    string? ModoAplicacaoEstagios = null,
    bool? AdiarEfeitoFimSemana = null,
    // Antecedência da geração automática do próximo título
    // (Fase 3, decisão F2): escolha do vendedor entre 10 e 5
    // dias. Nulo = sugestão pré-selecionada de 10 dias. A
    // automação é job da plataforma para todos (F1), sem
    // interruptor do vendedor.
    int? AntecedenciaGeracaoDias = null);
