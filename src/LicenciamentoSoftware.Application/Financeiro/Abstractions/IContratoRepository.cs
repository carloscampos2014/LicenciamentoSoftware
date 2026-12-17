using System.Data;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;

namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Lançada quando o índice único de contrato.licenca_id rejeita a
/// inserção (corrida entre dois cadastros sobre a mesma licença).
/// Decisão D1: um contrato por licença, para sempre.
/// </summary>
public sealed class LicencaJaVinculadaException : Exception
{
    public LicencaJaVinculadaException()
        : base("Licença já possui contrato vinculado.") { }
}

/// <summary>
/// Lançada quando a unicidade (contrato, período) ou
/// (contrato, tipo, número) rejeita a inserção do título — clique
/// duplo ou corrida na geração (decisão D3: gerar duas vezes não
/// duplica o período).
/// </summary>
public sealed class TituloJaGeradoException : Exception
{
    public TituloJaGeradoException()
        : base("Título deste período já foi gerado.") { }
}

/// <summary>
/// Lançada quando a trigger de saldo da V012 rejeita a baixa
/// (acima do saldo do título, estorno acima do total baixado ou
/// título cancelado). O handler traduz para erro de domínio
/// limpo — nunca 500 (decisão D5: excedente é conciliação da
/// Fase 4, não baixa).
/// </summary>
public sealed class BaixaRejeitadaException : Exception
{
    public BaixaRejeitadaException(string mensagem) : base(mensagem) { }
}

public interface IContratoRepository
{
    /// <summary>
    /// Dados da régua de inadimplência de um contrato do
    /// vendedor (tarefa 2.1): prazos vigentes, modo de
    /// aplicação e títulos abertos com saldo, para o cálculo
    /// puro de domínio. Contrato de outro vendedor (ou sem
    /// régua gravada) devolve null.
    /// </summary>
    Task<DadosReguaContratoResult?> ObterDadosReguaAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default);

    /// <summary>
    /// Dados da régua de todos os contratos do vendedor, para a
    /// lista de inadimplência (tarefa 2.6): prazos, modo,
    /// confirmação ativa e títulos abertos de cada contrato.
    /// </summary>
    Task<IReadOnlyList<DadosReguaContratoResult>>
        ListarDadosReguaContratosAsync(
            Guid idCliente, CancellationToken ct = default);

    /// <summary>
    /// Mesma leitura da régua dentro da transação da unidade de
    /// trabalho (baixa que encerra confirmação, tarefa 2.6):
    /// enxerga o lançamento recém-gravado.
    /// </summary>
    Task<DadosReguaContratoResult?> ObterDadosReguaTransacaoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, Guid contratoId, CancellationToken ct = default);

    /// <summary>
    /// Dados do cancelamento confirmado (tarefa 2.6, E5):
    /// política de devolução, horizonte e principal já baixado.
    /// Contrato de outro vendedor devolve null.
    /// </summary>
    Task<DadosCancelamentoResult?> ObterDadosCancelamentoAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default);

    /// <summary>Flag do módulo financeiro do vendedor (cliente).</summary>
    Task<bool> ModuloFinanceiroAtivoAsync(Guid idCliente, CancellationToken ct = default);

    /// <summary>
    /// Lote de contratos candidatos à geração automática do
    /// próximo título (Fase 3, tarefa 3.1, decisões F1/F2):
    /// assinatura não cancelada/encerrada de vendedor com o
    /// módulo ligado, em ordem de id, depois do cursor
    /// <paramref name="depoisDeContratoId"/> (null = primeiro
    /// lote). Compra única nunca entra; inadimplência não
    /// bloqueia. Implementação padrão vazia para dublês de
    /// teste antigos; o repositório de produção sobrescreve.
    /// </summary>
    Task<IReadOnlyList<ContratoGeracaoAutomaticaResult>>
        ListarContratosGeracaoAutomaticaAsync(
            Guid? depoisDeContratoId, int tamanhoLote,
            CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ContratoGeracaoAutomaticaResult>>([]);

    /// <summary>
    /// Lote de contratos candidatos à detecção automática dos
    /// estágios 1 e 2 (Fase 3, tarefa 3.2, decisões F1/F7):
    /// todo contrato do módulo (assinatura ou compra única —
    /// a régua vale para os dois), de vendedor com o módulo
    /// ligado, não cancelado, que tenha título aberto vencido
    /// na data de referência ou transição 1/2 registrada sem
    /// retorno a a_vencer (para fechar o episódio quando o
    /// pagamento regulariza). Ordem de id depois do cursor.
    /// Implementação padrão vazia para dublês de teste
    /// antigos; o repositório de produção sobrescreve.
    /// </summary>
    Task<IReadOnlyList<ContratoDeteccaoEstagiosResult>>
        ListarContratosDeteccaoEstagiosAsync(
            DateTime dataReferencia, Guid? depoisDeContratoId,
            int tamanhoLote, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ContratoDeteccaoEstagiosResult>>([]);

    /// <summary>
    /// Última transição de estágio registrada na trilha do
    /// contrato (tarefa 3.2), tenant-scoped: contrato de
    /// outro vendedor ou sem transição devolve null.
    /// Implementação padrão nula para dublês de teste antigos.
    /// </summary>
    Task<UltimaTransicaoEstagioResult?>
        ObterUltimaTransicaoEstagioAsync(
            Guid idCliente, Guid contratoId,
            CancellationToken ct = default)
        => Task.FromResult<UltimaTransicaoEstagioResult?>(null);

    /// <summary>
    /// Grava a transição de estágio detectada (1/2, ou 0 no
    /// retorno a a_vencer) na trilha, com ator "sistema",
    /// dentro da transação — só se ela ainda não foi
    /// registrada neste episódio (mesmo título, estágio maior
    /// ou igual já registrado sem retorno depois = no-op).
    /// Devolve true só quando gravou: rodar o job duas vezes
    /// não duplica trilha nem marco para a tarefa 3.3.
    /// Implementação padrão falsa para dublês de teste
    /// antigos; o repositório de produção sobrescreve.
    /// </summary>
    Task<bool> RegistrarTransicaoEstagioAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid? tituloId, int estagio,
        string descricao, string dadosDepoisJson,
        CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Lote de contratos candidatos à aplicação automática
    /// dos estágios 3 e 4 (Fase 5, tarefa 5.4, decisão H2):
    /// todo contrato do módulo — assinatura ou compra única
    /// — de vendedor com o módulo ligado (flag desligada não
    /// entra), não cancelado/encerrado, com título aberto
    /// vencido na data de referência. Sem flag do vendedor:
    /// a automação é da plataforma, para todos. Ordem de id
    /// depois do cursor. Implementação padrão vazia para
    /// dublês de teste antigos; produção sobrescreve.
    /// </summary>
    Task<IReadOnlyList<ContratoAplicacaoEstagiosResult>>
        ListarContratosAplicacaoEstagiosAsync(
            DateTime dataReferencia, Guid? depoisDeContratoId,
            int tamanhoLote, CancellationToken ct = default)
        => Task.FromResult<
            IReadOnlyList<ContratoAplicacaoEstagiosResult>>([]);

    /// <summary>
    /// Grava a aplicação automática do estágio 3 ou 4 na
    /// transação, com ator "sistema" (tarefa 5.4, H2):
    /// trava por contrato, confere de novo dentro da
    /// transação se já há estágio gravado maior ou igual
    /// (no-op idempotente, sem trilha duplicada) e se o
    /// aviso de tolerância já foi tentado para o título que
    /// manda — um dos marcos aceitos, qualquer resultado
    /// (enviado, falhou ou suprimido: falha de e-mail não
    /// adia o efeito, F7). Sem aviso, nada grava. Aplicando,
    /// encerra a gravação anterior menor, grava a nova com
    /// origem automática e o evento de trilha
    /// 'estagio_aplicado_automatico' com o motivo (dias de
    /// atraso, título e saldo), tudo na mesma transação.
    /// Implementação padrão para dublês antigos; produção
    /// sobrescreve.
    /// </summary>
    Task<AplicacaoEstagioAutomaticoRegistro>
        RegistrarAplicacaoEstagioAutomaticoAsync(
            IDbConnection connection, IDbTransaction transaction,
            Guid contratoId, Guid tituloId, int estagio,
            IReadOnlyList<string> marcosAvisoAceitos,
            string motivo, string descricao, string dadosDepoisJson,
            CancellationToken ct = default)
        => Task.FromResult(
            AplicacaoEstagioAutomaticoRegistro.JaAplicado);

    /// <summary>
    /// Lote de contratos candidatos aos avisos automáticos
    /// de cobrança (Fase 3, tarefa 3.3, decisões F1/F3):
    /// todo contrato do módulo (assinatura ou compra
    /// única) de vendedor com o módulo ligado, não
    /// cancelado/encerrado, com título aberto cujo marco
    /// pode estar vigente na data de referência (do aviso
    /// de 5 dias antes até a véspera da suspensão). Ordem
    /// de id depois do cursor. Implementação padrão vazia
    /// para dublês de teste antigos; produção sobrescreve.
    /// </summary>
    Task<IReadOnlyList<ContratoAvisoCobrancaResult>>
        ListarContratosAvisosCobrancaAsync(
            DateTime dataReferencia, Guid? depoisDeContratoId,
            int tamanhoLote, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ContratoAvisoCobrancaResult>>([]);

    /// <summary>
    /// Dados de envio do aviso de um contrato (tarefa
    /// 3.3): vendedor e cliente final, tenant-scoped.
    /// Implementação padrão nula para dublês antigos.
    /// </summary>
    Task<DadosAvisoContratoResult?> ObterDadosAvisoAsync(
        Guid idCliente, Guid contratoId,
        CancellationToken ct = default)
        => Task.FromResult<DadosAvisoContratoResult?>(null);

    /// <summary>
    /// Trava consultiva por (título, marco) dentro da
    /// transação do aviso: duas rodadas concorrentes do
    /// job não enviam o mesmo aviso duas vezes — a segunda
    /// espera, enxerga o registro e vira no-op.
    /// Implementação padrão vazia para dublês antigos.
    /// </summary>
    Task TravarAvisoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string marco,
        CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>
    /// True se o aviso (título, marco, canal e-mail) já
    /// foi tentado — enviado, falhou ou suprimido. Falha
    /// não é reenviada em loop (F3/F7) e supressão por
    /// opt-out não vira envio retroativo do mesmo marco.
    /// Implementação padrão falsa para dublês antigos.
    /// </summary>
    Task<bool> ExisteAvisoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string marco,
        CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Grava a tentativa de aviso e o evento de trilha
    /// 'aviso_cobranca' com ator "sistema" na mesma
    /// transação (spec 4.5). Devolve false sem gravar
    /// nada se a unicidade (título, marco, canal) já
    /// existia. Implementação padrão falsa para dublês.
    /// </summary>
    Task<bool> RegistrarAvisoCobrancaAsync(
        IDbConnection connection, IDbTransaction transaction,
        AvisoCobrancaRegistro aviso, string descricao,
        string dadosDepoisJson,
        CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>
    /// Último aviso de cada contrato pedido, tenant-scoped,
    /// para a Inadimplência mostrar falha/supressão (F7).
    /// Implementação padrão vazia para dublês antigos.
    /// </summary>
    Task<IReadOnlyList<UltimoAvisoContratoResult>>
        ListarUltimosAvisosAsync(
            Guid idCliente, IReadOnlyList<Guid> contratoIds,
            CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<UltimoAvisoContratoResult>>([]);

    /// <summary>
    /// Corrige o e-mail de cobrança e/ou o opt-out do
    /// cliente final do vendedor (tarefa 3.3, F3/LGPD),
    /// na transação. False quando o cliente final não é
    /// do vendedor (isolamento: nem aparece, nem abre).
    /// Implementação padrão falsa para dublês antigos.
    /// </summary>
    Task<bool> AtualizarAvisosClienteFinalAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, Guid clienteFinalId,
        string? emailCobranca, bool avisosOptOut,
        CancellationToken ct = default)
        => Task.FromResult(false);

    /// <summary>Sugestões globais da régua (padrões semeados, decisão 0.1).</summary>
    Task<IReadOnlyList<ReguaSugestaoResult>> ListarReguaGlobalAsync(
        CancellationToken ct = default);

    /// <summary>Padrão global da régua para a periodicidade, se existir.</summary>
    Task<ReguaSugestaoResult?> BuscarReguaGlobalAsync(
        string periodicidade, CancellationToken ct = default);

    /// <summary>
    /// Licença do vendedor com produto/cliente final herdados.
    /// Null quando a licença não existe ou é de outro vendedor
    /// (isolamento por tenant: nem aparece, nem abre).
    /// </summary>
    Task<LicencaDisponivelResult?> BuscarLicencaDoVendedorAsync(
        Guid idCliente, Guid licencaId, CancellationToken ct = default);

    /// <summary>Licenças ativas do vendedor sem nenhum contrato (D1).</summary>
    Task<IReadOnlyList<LicencaDisponivelResult>> ListarLicencasDisponiveisAsync(
        Guid idCliente, CancellationToken ct = default);

    /// <summary>True se a licença já tem contrato, em qualquer status (D1).</summary>
    Task<bool> LicencaJaTemContratoAsync(Guid licencaId, CancellationToken ct = default);

    Task<PagedResult<ContratoResult>> ListarAsync(
        Guid idCliente, string? status, string? clienteFinal,
        string? periodicidade, int pagina, int tamanhoPagina,
        CancellationToken ct = default);

    /// <summary>Detalhe tenant-scoped: contrato de outro vendedor é null.</summary>
    Task<ContratoDetalheResult?> BuscarPorIdAsync(
        Guid idCliente, Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<EventoTrilhaResult>> ListarTrilhaAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default);

    /// <summary>
    /// Títulos do vendedor com situação exibida e saldo (1.3).
    /// Situacao filtra pela situação exibida (aberto, a_vencer,
    /// vencido, baixado, cancelado).
    /// </summary>
    Task<PagedResult<TituloResult>> ListarTitulosAsync(
        Guid idCliente, string? situacao, string? clienteFinal,
        Guid? contratoId, int pagina, int tamanhoPagina,
        DateTime? vencimentoDe = null, DateTime? vencimentoAte = null,
        CancellationToken ct = default);

    /// <summary>
    /// Previsão simples de entradas do vendedor (tarefa 1.6):
    /// soma dos saldos dos títulos abertos em vencidos, próximos
    /// 30 dias e mês seguinte, calculada dos títulos — nenhum
    /// número digitado. Tenant-scoped pelo idCliente.
    /// </summary>
    Task<ResumoFinanceiroResult> ObterResumoAsync(
        Guid idCliente, CancellationToken ct = default);

    /// <summary>
    /// Dados crus da receita prevista do vendedor
    /// (Fase 5, tarefa 5.1, decisão H1): contratos de
    /// assinatura com prazos da régua e títulos abertos
    /// (para o estágio que decide quem projeta, leitura
    /// A2), títulos reais com vencimento no horizonte
    /// [inicioHorizonte, fimHorizonteExclusivo) para a
    /// coluna já faturado e o crédito pendente dos
    /// contratos (leitura A3). A projeção em si é
    /// cálculo puro do handler. Tenant-scoped pelo
    /// idCliente; referencia é o "hoje" da régua (E7),
    /// usado na vigência da configuração.
    /// </summary>
    Task<DadosReceitaPrevistaResult>
        ObterDadosReceitaPrevistaAsync(
            Guid idCliente, DateTime referencia,
            DateTime inicioHorizonte,
            DateTime fimHorizonteExclusivo,
            CancellationToken ct = default);

    /// <summary>
    /// Dados crus da carteira vencida do vendedor
    /// (Fase 5, tarefa 5.2, decisão H4): títulos abertos
    /// vencidos antes da referência com saldo de
    /// principal em aberto — a mesma fonte do total
    /// vencido do Resumo da Fase 1 — com a composição de
    /// encargos aberta calculada na leitura (decisão E3)
    /// e os prazos vigentes da régua de cada contrato,
    /// para o handler agrupar por faixa de atraso e por
    /// estágio calculado. Título renegociado não vem
    /// (quem conta é o acordo); contrato cancelado com
    /// saldo vem, marcado pelo status. Tenant-scoped
    /// pelo idCliente; referencia é o "hoje" da régua
    /// (E7), usado no vencimento e na vigência da
    /// configuração.
    /// </summary>
    Task<DadosCarteiraVencidaResult>
        ObterDadosCarteiraVencidaAsync(
            Guid idCliente, DateTime referencia,
            CancellationToken ct = default);

    /// <summary>
    /// Dados crus da taxa de recuperação e renovações
    /// do vendedor (Fase 5, tarefa 5.3, decisões H3 e
    /// H6): títulos com vencimento em
    /// [inicioCoorte, fimCoorteExclusivo) já vencidos
    /// até a referência, sem os cancelados, com os
    /// lançamentos de baixa/estorno de cada um e a data
    /// em que o acordo nasceu nos renegociados — a
    /// coorte é a dos vencidos do período, resolvidos
    /// em até 30 dias de cada vencimento — e os
    /// contratos de assinatura com prazos da régua e
    /// títulos abertos, para a lista de renovações dos
    /// próximos 60 dias com o suspenso marcado pelo
    /// estágio aplicado. A taxa e a janela são cálculo
    /// puro do handler. Tenant-scoped pelo idCliente;
    /// referencia é o "hoje" da régua (E7), usado no
    /// vencimento e na vigência da configuração.
    /// </summary>
    Task<DadosTaxaRecuperacaoResult>
        ObterDadosTaxaRecuperacaoAsync(
            Guid idCliente, DateTime referencia,
            DateTime inicioCoorte,
            DateTime fimCoorteExclusivo,
            CancellationToken ct = default);

    /// <summary>
    /// Todos os títulos de um contrato do vendedor, em ordem de
    /// número. Contrato de outro vendedor devolve lista vazia.
    /// </summary>
    Task<IReadOnlyList<TituloResult>> ListarTitulosDoContratoAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default);

    // -----------------------------------------------------------------
    // Escrita: sempre na conexão/transação da unidade de trabalho,
    // para contrato + régua + trilha gravarem na mesma transação.
    // -----------------------------------------------------------------

    /// <exception cref="LicencaJaVinculadaException">
    /// Índice único de licenca_id violado (D1).
    /// </exception>
    Task InserirContratoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Contrato contrato,
        string modoAplicacaoEstagios = "manual",
        bool adiarEfeitoFimSemana = false,
        CancellationToken ct = default);

    Task InserirConfiguracaoReguaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid idCliente, string? periodicidade,
        int diasCarencia, int diasAteRestrito, int diasAteSuspensao,
        int prazoXDias,
        int diasAteCancelamento = 90,
        decimal multaPercentual = 2,
        decimal jurosMensalPercentual = 1,
        CancellationToken ct = default);

    /// <summary>
    /// Grava o estágio duro aplicado na transação, com autor,
    /// motivo e a devolução proporcional registrada quando é
    /// cancelamento (E5): origem "vendedor" na confirmação do
    /// cancelamento (tarefa 2.6), "automatica" na aplicação
    /// dos estágios 3/4 pelo job (tarefa 5.4, H2), com o
    /// título que mandou quando a origem é automática.
    /// Devolve o id da gravação.
    /// </summary>
    Task<Guid> InserirConfirmacaoEstagioAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, int estagio, Guid? confirmadoPorUsuarioId,
        string motivo, long? devolucaoProporcionalCentavos,
        string origem = "vendedor", Guid? tituloId = null,
        CancellationToken ct = default);

    /// <summary>
    /// Encerra a confirmação ativa do contrato (reversão,
    /// substituição por estágio maior ou baixa que tira o
    /// atraso — tarefa 2.6), na transação. Devolve o estágio
    /// encerrado, ou null se não havia confirmação ativa.
    /// </summary>
    Task<int?> EncerrarConfirmacaoAtivaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string motivoEncerramento,
        CancellationToken ct = default);

    Task InserirEventoTrilhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default);

    /// <summary>
    /// Mesmo evento de trilha com o ator explícito: "vendedor"
    /// no manual, "sistema" na geração automática da Fase 3
    /// (origem automática na trilha, spec 4.5). A padrão cai
    /// na sobrecarga antiga para dublês de teste; produção
    /// sobrescreve gravando o ator.
    /// </summary>
    Task InserirEventoTrilhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson, string ator,
        CancellationToken ct = default)
        => InserirEventoTrilhaAsync(
            connection, transaction, contratoId, tipoEvento,
            descricao, atorUsuarioId, dadosDepoisJson, ct);

    /// <exception cref="TituloJaGeradoException">
    /// Unicidade (contrato, período) ou (contrato, tipo, número)
    /// violada (decisão D3).
    /// </exception>
    Task InserirTituloAsync(
        IDbConnection connection, IDbTransaction transaction,
        Titulo titulo, CancellationToken ct = default);

    /// <summary>Evento de trilha ligado ao título (ex.: titulo_gerado).</summary>
    Task InserirEventoTrilhaTituloAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid tituloId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default);

    /// <summary>
    /// Evento de trilha do título com ator explícito
    /// ("sistema" na geração automática, Fase 3). A padrão
    /// cai na sobrecarga antiga para dublês de teste;
    /// produção sobrescreve gravando o ator.
    /// </summary>
    Task InserirEventoTrilhaTituloAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid tituloId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson, string ator,
        CancellationToken ct = default)
        => InserirEventoTrilhaTituloAsync(
            connection, transaction, contratoId, tituloId,
            tipoEvento, descricao, atorUsuarioId, dadosDepoisJson, ct);

    // -----------------------------------------------------------------
    // Baixas e estorno (tarefa 1.4, decisão D5). Leitura sempre
    // tenant-scoped: título/baixa de outro vendedor é null.
    // -----------------------------------------------------------------

    /// <summary>Título do vendedor com saldo e situação exibida.</summary>
    Task<TituloResult?> BuscarTituloDoVendedorAsync(
        Guid idCliente, Guid tituloId, CancellationToken ct = default);

    /// <summary>Baixa/estorno do vendedor, com o contrato do título.</summary>
    Task<BaixaResult?> BuscarBaixaDoVendedorAsync(
        Guid idCliente, Guid baixaId, CancellationToken ct = default);

    /// <summary>
    /// Histórico de baixas e estornos de um título do vendedor, em
    /// ordem de lançamento. Título de outro vendedor: lista vazia.
    /// </summary>
    Task<IReadOnlyList<BaixaResult>> ListarBaixasDoTituloAsync(
        Guid idCliente, Guid tituloId, CancellationToken ct = default);

    /// <summary>
    /// Dados crus dos encargos de um título do vendedor (tarefa
    /// 2.2, decisão E3): valor, vencimento, percentuais vigentes
    /// e lançamentos, para a função pura de domínio calcular a
    /// composição aberta em qualquer data. Título de outro
    /// vendedor devolve null.
    /// </summary>
    Task<DadosEncargosTituloResult?> ObterDadosEncargosTituloAsync(
        Guid idCliente, Guid tituloId, CancellationToken ct = default);

    /// <summary>
    /// Grava o lançamento (baixa positiva ou estorno negativo) na
    /// transação da unidade de trabalho e devolve o id, com a
    /// decomposição juros/multa/principal da decisão E3 (null
    /// nos três = sem decomposição). A trigger mantém o status
    /// do título pelo principal abatido e rejeita excesso de
    /// principal, estorno acima do baixado ou título cancelado.
    /// </summary>
    /// <exception cref="BaixaRejeitadaException">
    /// Saldo excedido, estorno acima do baixado ou título cancelado.
    /// </exception>
    Task<Guid> InserirBaixaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string tipo, long valorCentavos,
        DateTime dataBaixa, string? formaRecebimento, string origem,
        string? observacao, Guid? registradoPor, Guid? estornoDeId,
        long? valorJurosCentavos, long? valorMultaCentavos,
        long? valorPrincipalCentavos,
        CancellationToken ct = default);

    /// <summary>
    /// Mesmo lançamento com o id da transação do
    /// provedor e a diferença de tolerância absorvida
    /// (Fase 4, tarefa 4.5, decisão G5): a baixa
    /// automática grava o valor realmente recebido, a
    /// decomposição fecha a composição fotografada e a
    /// diferença (fotografado menos recebido, até
    /// R$ 1,00) fecha a conta sem saldo residual. O
    /// índice único (título, transação) barra baixar a
    /// mesma transação duas vezes. A padrão cai na
    /// sobrecarga antiga para dublês de teste; produção
    /// sobrescreve gravando os dois campos.
    /// </summary>
    Task<Guid> InserirBaixaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, string tipo, long valorCentavos,
        DateTime dataBaixa, string? formaRecebimento, string origem,
        string? observacao, Guid? registradoPor, Guid? estornoDeId,
        long? valorJurosCentavos, long? valorMultaCentavos,
        long? valorPrincipalCentavos,
        string? idTransacaoProvedor,
        long diferencaToleranciaCentavos,
        CancellationToken ct = default)
        => InserirBaixaAsync(
            connection, transaction, tituloId, tipo,
            valorCentavos, dataBaixa, formaRecebimento,
            origem, observacao, registradoPor, estornoDeId,
            valorJurosCentavos, valorMultaCentavos,
            valorPrincipalCentavos, ct);

    /// <summary>
    /// Marca o título original como renegociado (tarefa 2.7,
    /// decisão E4) na transação do acordo: só título aberto
    /// marca; devolve false se ele já não estava aberto (corrida
    /// com baixa/renegociação). O original nunca é apagado nem
    /// baixado — quem recebe baixa é o título do acordo.
    /// </summary>
    Task<bool> MarcarTituloRenegociadoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, CancellationToken ct = default);

    /// <summary>
    /// Títulos de período quitados do contrato, em ordem de número,
    /// lidos na transação (depois do lançamento) para o recálculo
    /// da vigência derivada (seção 4.3). DataQuitacao é a data da
    /// baixa que completou o valor do título. Período renegociado
    /// (tarefa 2.7) conta uma vez só, quando toda a cadeia do
    /// acordo está quitada (toda folha baixada, ao menos um
    /// descendente), com os meses do maior título da cadeia — a
    /// junção estende os dois períodos — e DataQuitacao na maior
    /// data de baixa dos descendentes quitados.
    /// </summary>
    Task<IReadOnlyList<Domain.ValueObjects.TituloQuitado>>
        ListarTitulosQuitadosAsync(
            IDbConnection connection, IDbTransaction transaction,
            Guid contratoId, CancellationToken ct = default);

    /// <summary>
    /// True se a compra única está quitada por completo (existe
    /// título, nenhum aberto ou cancelado e ao menos um baixado),
    /// lido na transação — última quitação torna a licença
    /// definitiva e encerra o contrato (1.4). Parcela renegociada
    /// com o acordo baixado conta como quitada (tarefa 2.7);
    /// acordo ainda aberto bloqueia a definitiva.
    /// </summary>
    Task<bool> CompraUnicaQuitadaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, CancellationToken ct = default);

    /// <summary>
    /// Move a vigência técnica da licença (licenca_periodo) para o
    /// fim derivado dos títulos quitados, na transação. Cria a
    /// linha se a licença ainda não tem período; se tem, só o
    /// data_fim muda — o financeiro é quem move a vigência (4.3).
    /// </summary>
    Task AtualizarVigenciaLicencaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid licencaId, DateTime dataInicio, DateTime dataFim,
        CancellationToken ct = default);

    /// <summary>Status do contrato (encerrar na compra única quitada; reabrir no estorno).</summary>
    Task AtualizarStatusContratoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string status, CancellationToken ct = default);

    // -----------------------------------------------------------------
    // Ampliação e redução de quantidade (tarefa 1.5, decisões
    // 0.3/D6). Ampliação vale na hora no contrato e na licença;
    // redução fica pendente até o próximo título ser gerado.
    // -----------------------------------------------------------------

    /// <summary>
    /// Grava a quantidade vigente do contrato, o valor do período
    /// recalculado dela e a redução pendente (null = nenhuma), na
    /// transação da unidade de trabalho.
    /// </summary>
    Task AtualizarQuantidadeContratoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, int quantidadeContratada,
        long valorPeriodoCentavos, int? quantidadePendente,
        CancellationToken ct = default);

    /// <summary>
    /// Move a quantidade técnica da licença (licenca_usuarios ou
    /// licenca_instalacao, conforme o tipo de contagem do
    /// contrato) — é o limite que a validação lê. Cria a linha se
    /// a licença ainda não tem detalhe desse tipo.
    /// </summary>
    Task AtualizarQuantidadeLicencaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid licencaId, string tipoContagem, int quantidade,
        CancellationToken ct = default);

    // -----------------------------------------------------------------
    // Migração de periodicidade (Fase 5, tarefa 5.6, decisão
    // H7, leituras A5/A6). A plataforma lista os elegíveis dos
    // dados reais e registra a troca como pendente; ela entra
    // quando o próximo título é gerado, sem mudar título já
    // gerado. Desconto e comunicação da oferta são do
    // vendedor — nenhum envio de campanha na plataforma.
    // -----------------------------------------------------------------

    /// <summary>
    /// Dados crus dos contratos mensais ativos do
    /// vendedor para a lista de migração (tarefa 5.6):
    /// termos vigentes e pendentes, cobertura de
    /// títulos já gerados, períodos pagos e título
    /// vencido com saldo na referência. A elegibilidade
    /// (A5: em dia, pelo menos um período pago, fora do
    /// teste) é cálculo puro do handler.
    /// Tenant-scoped pelo idCliente; referencia é o
    /// "hoje" da régua (E7). Implementação padrão vazia
    /// para dublês de teste antigos; produção
    /// sobrescreve.
    /// </summary>
    Task<IReadOnlyList<DadosContratoMigracaoResult>>
        ListarDadosMigracaoPeriodicidadeAsync(
            Guid idCliente, DateTime referencia,
            CancellationToken ct = default)
        => Task.FromResult<
            IReadOnlyList<DadosContratoMigracaoResult>>([]);

    /// <summary>
    /// Registra (ou substitui) a troca de periodicidade
    /// pendente do contrato, na transação: nova
    /// periodicidade, novo preço unitário mensal e
    /// desconto que o acompanha — o desconto do
    /// vendedor vira o novo preço no próprio contrato
    /// (A6), sem tabela de campanha. Periodicidade
    /// nula cancela a troca pendente. Nada muda no
    /// período corrente nem em título já gerado: a
    /// troca só entra na geração do próximo título.
    /// Implementação padrão vazia para dublês antigos;
    /// produção sobrescreve.
    /// </summary>
    Task AtualizarMigracaoPendenteAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string? periodicidadePendente,
        long? precoUnitarioPendenteCentavos,
        decimal? descontoPendentePercentual,
        CancellationToken ct = default)
        => Task.CompletedTask;

    /// <summary>
    /// Aplica a troca pendente na geração do próximo
    /// título, na mesma transação (tarefa 5.6): a
    /// periodicidade, o preço unitário e o desconto
    /// pendentes viram os vigentes, o valor do período
    /// é o recalculado dos termos novos, a pendência
    /// limpa, a âncora do ciclo novo é o início do
    /// período do título que nasceu e os termos do
    /// ciclo anterior ficam gravados para a projeção
    /// não reescrever os meses antes da virada.
    /// Implementação padrão vazia para dublês antigos;
    /// produção sobrescreve.
    /// </summary>
    Task AplicarMigracaoPeriodicidadeAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string periodicidadeNova,
        long precoUnitarioNovoCentavos,
        decimal descontoNovoPercentual,
        long valorPeriodoNovoCentavos,
        DateTime inicioCicloAtual,
        string periodicidadeAnterior,
        long valorPeriodoAnteriorCentavos,
        DateTime? inicioCicloAnterior,
        CancellationToken ct = default)
        => Task.CompletedTask;

    // -----------------------------------------------------------------
    // Faturas (Fase 3, tarefa 3.4, decisões F4/F5). A fatura
    // nasce junto com o título, na mesma transação; título
    // anterior à Fase 3 ganha a dele sob demanda, uma a uma.
    // -----------------------------------------------------------------

    /// <summary>
    /// Emite a fatura do título na transação da unidade de
    /// trabalho, fotografando emissor, cliente final, item,
    /// valores, vencimento e a regra declarada de
    /// multa/juros, com numeração mês/ano da competência/
    /// documento do vendedor/sequência contínua (F5) e
    /// evento de trilha na mesma transação. Idempotente:
    /// título que já tem fatura devolve a existente, sem
    /// duplicar nem gravar trilha nova. Título do acordo de
    /// renegociação emite substituta ligada à fatura do
    /// original — emitindo antes a do original quando ele
    /// ainda não tinha (título anterior à Fase 3), para a
    /// cadeia nunca nascer quebrada. Origem "automática"
    /// grava ator sistema; as demais, vendedor.
    /// Implementação padrão nula para dublês de teste
    /// antigos; o repositório de produção sobrescreve.
    /// </summary>
    Task<FaturaResult?> EmitirFaturaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid tituloId, Guid? atorUsuarioId, string origem,
        CancellationToken ct = default)
        => Task.FromResult<FaturaResult?>(null);

    /// <summary>
    /// Faturas do vendedor com status derivado na leitura
    /// (a_vencer, vencida, paga, renegociada, cancelada),
    /// tenant-scoped. Status filtra pelo derivado.
    /// Implementação padrão vazia para dublês antigos.
    /// </summary>
    Task<PagedResult<FaturaResult>> ListarFaturasAsync(
        Guid idCliente, string? status, string? clienteFinal,
        Guid? contratoId, int pagina, int tamanhoPagina,
        CancellationToken ct = default)
        => Task.FromResult(new PagedResult<FaturaResult>(
            [], 0, pagina, tamanhoPagina));

    /// <summary>
    /// Fatura do vendedor pelo id, com a cadeia de
    /// substitutas. Fatura de outro vendedor devolve null.
    /// Implementação padrão nula para dublês antigos.
    /// </summary>
    Task<FaturaResult?> BuscarFaturaAsync(
        Guid idCliente, Guid faturaId,
        CancellationToken ct = default)
        => Task.FromResult<FaturaResult?>(null);

    /// <summary>
    /// Fatura vigente do título do vendedor, quando já
    /// emitida. Título sem fatura (anterior à Fase 3, sem
    /// emissão sob demanda) ou de outro vendedor: null.
    /// Implementação padrão nula para dublês antigos.
    /// </summary>
    Task<FaturaResult?> BuscarFaturaDoTituloAsync(
        Guid idCliente, Guid tituloId,
        CancellationToken ct = default)
        => Task.FromResult<FaturaResult?>(null);

    /// <summary>
    /// Registra, corrige ou limpa (tipo/número nulos) a
    /// referência do documento fiscal do vendedor na
    /// fatura (tarefa 3.6), na transação da unidade de
    /// trabalho e tenant-scoped: fatura de outro
    /// vendedor devolve null e nada muda. É o único
    /// campo da fatura que muda depois da emissão — a
    /// fotografia continua imutável, garantido também
    /// pelo trigger no banco (V025). Devolve a fatura
    /// já com a referência nova. Implementação padrão
    /// nula para dublês de teste antigos; o repositório
    /// de produção sobrescreve.
    /// </summary>
    Task<FaturaResult?> AtualizarReferenciaFiscalFaturaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, Guid faturaId,
        string? tipo, string? numero,
        Guid? atorUsuarioId,
        CancellationToken ct = default)
        => Task.FromResult<FaturaResult?>(null);
}
