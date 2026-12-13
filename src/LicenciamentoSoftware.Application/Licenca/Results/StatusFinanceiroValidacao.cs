using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Licenca.Results;

/// <summary>
/// Status financeiro da licença devolvido na validação
/// (spec Fase 2, tarefa 2.3, decisão E6): campos aditivos e
/// opcionais, presentes só quando há contrato financeiro com
/// a flag do vendedor ligada. Licença sem contrato valida
/// exatamente como antes do módulo — mesmo corpo, mesmo HTTP.
///
/// O estágio devolvido é o APLICADO (tarefa 2.6, decisões
/// E1/E2): no modo manual, estágio duro sem confirmação do
/// vendedor não suspende nem cancela — devolve o teto aplicado
/// (tolerância ou último confirmado) com EstagioCalculado e
/// AguardandoConfirmacao dizendo o que falta clicar; no
/// automático, aplicado acompanha o calculado, exceto o
/// cancelamento (5), que sempre pede confirmação e, sem ela,
/// devolve suspensa aguardando confirmação. Data de
/// referência em America/Sao_Paulo (decisão E7). A plataforma devolve
/// estágio, vencimento, quantidade contratada, prazo X e a
/// mensagem-padrão; quem bloqueia o login, entra em somente
/// leitura ou preserva o assento de admin é o software do
/// vendedor, ao ler este status (fronteira da seção 4.8).
/// Estágios 0 a 3 validam com aviso (HTTP 200); 422 só em
/// suspenso (4) e cancelado (5).
/// </summary>
public sealed record StatusFinanceiroValidacao(
    int Estagio,
    string StatusFinanceiro,
    DateTime? Vencimento,
    int QuantidadeContratada,
    int PrazoXDias,
    int DiasAtraso,
    DateTime? ProximoMarcoEm,
    string? Mensagem,
    int EstagioCalculado = 0,
    string StatusFinanceiroCalculado = "a_vencer",
    bool AguardandoConfirmacao = false,
    DateTime? EfeitoAdiadoAte = null)
{
    /// <summary>Mensagem-padrão do estágio 4 (tarefa 2.3).</summary>
    public const string MensagemLicencaSuspensa = "Licença suspensa.";

    /// <summary>Mensagem-padrão do estágio 5.</summary>
    public const string MensagemLicencaCancelada = "Licença cancelada.";

    /// <summary>
    /// Calcula o status dos dados crus da régua do contrato da
    /// licença na data de referência. Vencimento é o do título
    /// que manda (o mais antigo em aberto com saldo); sem
    /// título aberto, vem nulo e o estágio é 0 — ou o estado
    /// final do contrato cancelado/encerrado (seção 4.1).
    /// </summary>
    public static StatusFinanceiroValidacao Calcular(
        DadosReguaValidacao dados,
        DateTime dataReferencia)
    {
        var prazos = new PrazosRegua(
            dados.DiasCarencia,
            dados.DiasAteRestrito,
            dados.DiasAteSuspensao,
            dados.PrazoXDias,
            dados.DiasAteCancelamento);
        var calculado = ReguaInadimplencia.Calcular(
            dados.StatusContrato,
            dados.TitulosAbertos,
            prazos,
            dataReferencia);

        var aplicado = EstagioAplicadoRegua.Calcular(
            calculado, prazos, dados.ModoAplicacaoEstagios,
            dados.EstagioConfirmado, dados.AdiarEfeitoFimSemana,
            dataReferencia);
        return new StatusFinanceiroValidacao(
            aplicado.Estagio,
            aplicado.StatusFinanceiro,
            calculado.VencimentoTituloQueManda,
            dados.QuantidadeContratada,
            dados.PrazoXDias,
            calculado.DiasAtraso,
            calculado.ProximoMarcoEm,
            aplicado.Estagio switch
            {
                4 => MensagemLicencaSuspensa,
                5 => MensagemLicencaCancelada,
                _ => null,
            },
            calculado.Estagio,
            calculado.StatusFinanceiro,
            aplicado.AguardandoConfirmacao,
            aplicado.EfeitoAdiadoAte);
    }

    /// <summary>
    /// Status financeiro da licença para os handlers de
    /// validação (login e instalação falam a mesma conta):
    /// nulo com a flag do vendedor desligada — nenhum estágio
    /// vaza (T2.3.3) — ou sem contrato financeiro legível.
    /// A data de referência é o "hoje" em America/Sao_Paulo
    /// (decisão E7), derivada do relógio injetado.
    /// </summary>
    public static async Task<StatusFinanceiroValidacao?> ObterAsync(
        IValidacaoLicencaRepository repo,
        LicencaValidacaoInfo licenca,
        DateTime utcNow,
        CancellationToken ct = default)
    {
        if (!licenca.ModuloFinanceiroAtivo)
            return null;

        var dados = await repo.BuscarReguaFinanceiraAsync(licenca.Id, ct);
        if (dados is null)
            return null;

        var referencia = ReguaInadimplencia.DataReferencia(
            new DateTimeOffset(
                DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)));
        return Calcular(dados, referencia);
    }
}
