using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Notificação de webhook como ela chega do
/// provedor (Fase 4, tarefa 4.4): só identificadores
/// e a assinatura. Valor, estado e pagador nunca são
/// lidos daqui — vêm da consulta à API do provedor
/// com a credencial do dono da cobrança (G4).
/// </summary>
public sealed record NotificacaoWebhookProvedor(
    string Provedor,
    string? IdEvento,
    string? IdRecurso,
    string? Tipo,
    string? IdRequisicao,
    string? Assinatura);

/// <summary>
/// Desfecho do webhook para o endpoint responder ao
/// provedor: aceito e duplicado respondem sucesso
/// (reentregar não muda nada); rejeitado responde
/// genérico, sem dizer se a cobrança existe;
/// consulta falhou pede reentrega, porque o evento
/// é válido mas o detalhe não pôde ser confirmado.
/// </summary>
public enum ResultadoWebhookProvedor
{
    Aceito,
    Duplicado,
    Rejeitado,
    ConsultaFalhou,
}

/// <summary>Resultado do processamento do webhook.</summary>
public sealed record WebhookProvedorResultado(
    ResultadoWebhookProvedor Resultado,
    string? Motivo);

/// <summary>Porta do webhook do provedor (tarefa 4.4).</summary>
public interface IWebhookProvedorService
{
    Task<WebhookProvedorResultado> ProcessarAsync(
        NotificacaoWebhookProvedor notificacao,
        CancellationToken ct = default);
}

/// <summary>
/// Webhook de pagamento do provedor Pix (Fase 4,
/// tarefa 4.4, issue #299; decisão G4 fechada em
/// 15/12/2026).
///
/// O endpoint é público por necessidade — quem chama
/// é o provedor, sem sessão de usuário. A
/// autenticação é a assinatura: o dono é encontrado
/// pela cobrança do id do recurso e a assinatura é
/// validada com o segredo daquele vendedor/ambiente
/// (o ambiente gravado na cobrança, G7 — trocar o
/// ambiente ativo não invalida webhook de cobrança
/// antiga), em tempo constante, atrás da interface
/// do provedor. Assinatura inválida, recurso
/// desconhecido ou notificação sem recurso:
/// rejeitado, registrado e nenhum efeito — e a
/// resposta é a mesma nos três casos, sem vazar se
/// a cobrança existe.
///
/// Notificação válida não baixa nada sozinha: o
/// detalhe é consultado na API do provedor com a
/// credencial do vendedor antes de qualquer efeito
/// (G4), e referência/id conferem com a cobrança
/// nossa. O evento grava com chave única — o mesmo
/// evento entregue N vezes produz um registro e um
/// efeito só; evento fora de ordem não regride
/// cobrança encerrada. Consulta ao provedor
/// falhando registra a tentativa e pede reentrega:
/// a chave só é consumida quando o evento conclui.
///
/// Com o detalhe consultado, a rotina de conciliação
/// (tarefa 4.5) decide na mesma transação do evento:
/// baixa automática com a tolerância de R$ 1,00
/// (G5), reversão de estorno confirmado (G6), fila de
/// divergências ou nada — o mesmo evento 2 vezes
/// baixa 1 vez só, sobre a chave única do evento e o
/// índice (título, transação) da baixa. Módulo
/// financeiro desligado não bloqueia o registro:
/// dinheiro que entrou na conta do vendedor não pode
/// sumir porque a flag desligou; o efeito espera na
/// fila de conciliação. Nenhuma credencial entra em
/// evento, trilha ou log.
/// </summary>
public sealed class WebhookProvedorService
    : IWebhookProvedorService
{
    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly IEventoProvedorRepository _eventos;
    private readonly IProtetorCredencialProvedor _protetor;
    private readonly IProvedorPix _provedor;
    private readonly IConciliacaoPixService _conciliacao;
    private readonly Func<IUnitOfWork> _uowFactory;
    private readonly ILogger<WebhookProvedorService> _logger;

    private static readonly Action<ILogger, string, Exception?>
        _logRejeitado =
            LoggerMessage.Define<string>(
                LogLevel.Warning,
                new EventId(1, "WebhookProvedor_Rejeitado"),
                "[WebhookProvedor] Notificação rejeitada: {Motivo}");

    private static readonly Action<ILogger, string, Exception?>
        _logConsultaFalhou =
            LoggerMessage.Define<string>(
                LogLevel.Warning,
                new EventId(2, "WebhookProvedor_ConsultaFalhou"),
                "[WebhookProvedor] Consulta ao provedor falhou: {Motivo}");

    public WebhookProvedorService(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais,
        IEventoProvedorRepository eventos,
        IProtetorCredencialProvedor protetor,
        IProvedorPix provedor,
        IConciliacaoPixService conciliacao,
        Func<IUnitOfWork> uowFactory,
        ILogger<WebhookProvedorService> logger)
    {
        _contratos = contratos;
        _credenciais = credenciais;
        _eventos = eventos;
        _protetor = protetor;
        _provedor = provedor;
        _conciliacao = conciliacao;
        _uowFactory = uowFactory;
        _logger = logger;
    }

    public async Task<WebhookProvedorResultado> ProcessarAsync(
        NotificacaoWebhookProvedor notificacao,
        CancellationToken ct = default)
    {
        var provedor = Limpar(notificacao.Provedor, 30)
            ?? "mercado_pago";
        var idRecurso = Limpar(notificacao.IdRecurso, 120);
        var idEvento = Limpar(notificacao.IdEvento, 120);
        var tipo = Limpar(notificacao.Tipo, 60);

        if (idRecurso is null)
        {
            return await RejeitarAsync(
                provedor, idEvento, idRecurso, tipo,
                notificacao.Assinatura,
                cobranca: null,
                motivo: "notificacao_sem_recurso",
                descricao: "Notificação de webhook sem id " +
                    "do recurso: rejeitada e registrada, " +
                    "nenhum efeito.",
                ct);
        }

        var candidatas = await _eventos
            .BuscarCobrancasPorIdProvedorAsync(
                provedor, idRecurso, ct);
        if (candidatas.Count == 0)
        {
            return await RejeitarAsync(
                provedor, idEvento, idRecurso, tipo,
                notificacao.Assinatura,
                cobranca: null,
                motivo: "cobranca_desconhecida",
                descricao: "Notificação de webhook de " +
                    "cobrança desconhecida: rejeitada e " +
                    "registrada, nenhum efeito.",
                ct);
        }

        // A assinatura decide a dona entre as
        // candidatas: segredo do ambiente gravado em
        // cada cobrança (G7), nunca o do ambiente
        // ativo de hoje.
        LinhaCobrancaPix? dona = null;
        CredencialProvedor? credencialDona = null;
        foreach (var candidata in candidatas)
        {
            var credencial = await CredencialDeAsync(
                candidata, ct);
            if (credencial?.SegredoWebhook is null)
                continue;
            if (_provedor.ValidarAssinaturaWebhook(
                    credencial.SegredoWebhook,
                    idRecurso,
                    notificacao.IdRequisicao,
                    notificacao.Assinatura))
            {
                dona = candidata;
                credencialDona = credencial;
                break;
            }
        }

        if (dona is null || credencialDona is null)
        {
            // Trilha só quando a dona é inequívoca:
            // com mais de uma candidata, registrar no
            // vendedor errado seria pior que não
            // registrar — o evento fica na tabela.
            return await RejeitarAsync(
                provedor, idEvento, idRecurso, tipo,
                notificacao.Assinatura,
                cobranca: candidatas.Count == 1
                    ? candidatas[0]
                    : null,
                motivo: "assinatura_invalida",
                descricao: "Notificação de webhook com " +
                    "assinatura inválida: rejeitada e " +
                    "registrada, nenhuma baixa.",
                ct);
        }

        // Reentrega de evento já concluído: duplicado
        // sem consultar o provedor de novo. A corrida
        // entre duas entregas simultâneas continua
        // barrada pela chave única na gravação.
        var chave = ChaveValida(
            provedor, idEvento, idRecurso, tipo,
            notificacao.Assinatura);
        if (await _eventos.EventoJaProcessadoAsync(
                chave, ct))
        {
            return new WebhookProvedorResultado(
                ResultadoWebhookProvedor.Duplicado, null);
        }

        // Detalhe só da consulta ao provedor (G4):
        // o corpo do webhook não diz valor nem estado.
        var consulta = await _provedor.ConsultarCobrancaAsync(
            credencialDona, idRecurso, ct);
        if (!consulta.Sucesso || consulta.Valor is null)
        {
            var motivo = consulta.Erro?.Mensagem
                ?? "provedor não devolveu a cobrança";
            _logConsultaFalhou(_logger, motivo, null);
            var insercao = await GravarEventoAsync(
                new NovoEventoProvedor(
                    Guid.NewGuid(), provedor,
                    chave,
                    idEvento, idRecurso, tipo,
                    AssinaturaValida: true,
                    dona.IdCliente, dona.Id, dona.Ambiente,
                    EstadoProvedor: null,
                    ValorCobrancaProvedorCentavos: null,
                    ValorPagoCentavos: null,
                    IdTransacaoProvedor: null,
                    Resultado: "consulta_falhou",
                    Motivo: Limpar(motivo, 500)),
                dona,
                tipoTrilha: "webhook_provedor_recebido",
                descricao: "Webhook válido recebido, mas a " +
                    "consulta ao provedor falhou (" +
                    motivo + "): nenhum efeito, o " +
                    "provedor deve reentregar e a " +
                    "conferência periódica é a reserva.",
                ct);
            return insercao.Insercao == InsercaoEventoProvedor.Duplicado
                ? new WebhookProvedorResultado(
                    ResultadoWebhookProvedor.Duplicado, null)
                : new WebhookProvedorResultado(
                    ResultadoWebhookProvedor.ConsultaFalhou,
                    "consulta_ao_provedor_falhou");
        }

        var detalhe = consulta.Valor;
        return await GravarEventoEConciliarAsync(
            provedor, chave, idEvento, idRecurso, tipo,
            dona, detalhe, ct);
    }

    // Evento + conciliação na mesma transação: o
    // evento grava primeiro (resultado provisório,
    // invisível fora da transação) para a fila poder
    // referenciá-lo; a conciliação decide baixa,
    // reversão, fila ou nada; o resultado final fecha
    // o evento antes do commit. Evento duplicado na
    // corrida desfaz tudo — o efeito já aconteceu na
    // primeira entrega.
    private async Task<WebhookProvedorResultado>
        GravarEventoEConciliarAsync(
            string provedor, string chave,
            string? idEvento, string idRecurso,
            string? tipo, LinhaCobrancaPix dona,
            CobrancaProvedor detalhe, CancellationToken ct)
    {
        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            var eventoId = Guid.NewGuid();
            var insercao = await _eventos.InserirEventoAsync(
                uow.Connection, uow.Transaction,
                new NovoEventoProvedor(
                    eventoId, provedor, chave,
                    idEvento, idRecurso, tipo,
                    AssinaturaValida: true,
                    dona.IdCliente, dona.Id, dona.Ambiente,
                    detalhe.Estado.ToString(),
                    detalhe.ValorCentavos,
                    detalhe.ValorPagoCentavos,
                    Limpar(detalhe.IdTransacao, 120),
                    "paga_aguardando_baixa",
                    Motivo: null),
                ct);
            if (insercao.Insercao
                == InsercaoEventoProvedor.Duplicado)
            {
                await uow.RollbackAsync(ct);
                return new WebhookProvedorResultado(
                    ResultadoWebhookProvedor.Duplicado, null);
            }

            var conciliacao = await _conciliacao
                .ConciliarAsync(
                    uow,
                    new PedidoConciliacaoPix(
                        dona, detalhe, insercao.EventoId,
                        "webhook"),
                    ct);
            await _eventos.AtualizarResultadoEventoAsync(
                uow.Connection, uow.Transaction,
                insercao.EventoId,
                conciliacao.ResultadoEvento,
                Limpar(conciliacao.Motivo, 500), ct);
            await _eventos.MarcarUltimoWebhookAsync(
                uow.Connection, uow.Transaction,
                dona.IdCliente, ct);
            await _contratos.InserirEventoTrilhaTituloAsync(
                uow.Connection, uow.Transaction,
                dona.ContratoId, dona.TituloId,
                "webhook_provedor_recebido",
                "Webhook válido: " + conciliacao.Descricao,
                atorUsuarioId: null,
                JsonSerializer.Serialize(new
                {
                    Origem = "automática",
                    EventoProvedorId = insercao.EventoId,
                    Provedor = provedor,
                    IdEventoProvedor = idEvento,
                    IdRecursoProvedor = idRecurso,
                    Tipo = tipo,
                    AssinaturaValida = true,
                    Resultado = conciliacao.ResultadoEvento,
                    conciliacao.Motivo,
                    EstadoProvedor = detalhe.Estado.ToString(),
                    detalhe.ValorPagoCentavos,
                    IdTransacaoProvedor =
                        Limpar(detalhe.IdTransacao, 120),
                    CobrancaPixId = dona.Id,
                    dona.Referencia,
                    dona.Ambiente,
                    conciliacao.BaixaId,
                }),
                "sistema", ct);
            await uow.CommitAsync(ct);
            return new WebhookProvedorResultado(
                ResultadoWebhookProvedor.Aceito, null);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    private async Task<CredencialProvedor?> CredencialDeAsync(
        LinhaCobrancaPix cobranca, CancellationToken ct)
    {
        if (!AmbienteProvedorTexto.TentarParse(
                cobranca.Ambiente, out var ambiente))
            return null;
        var linha = await _credenciais.BuscarAsync(
            cobranca.IdCliente, ambiente, ct);
        if (linha is null)
            return null;
        try
        {
            return new CredencialProvedor(
                ambiente,
                _protetor.Desproteger(
                    linha.AccessTokenProtegido),
                _protetor.Desproteger(
                    linha.SegredoWebhookProtegido));
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException)
        {
            // Credencial ilegível (chave de proteção
            // trocada): trata como assinatura que não
            // valida, sem vazar detalhe na resposta.
            return null;
        }
    }

    private async Task<WebhookProvedorResultado> RejeitarAsync(
        string provedor, string? idEvento, string? idRecurso,
        string? tipo, string? assinatura,
        LinhaCobrancaPix? cobranca, string motivo,
        string descricao, CancellationToken ct)
    {
        _logRejeitado(_logger, motivo, null);
        await GravarEventoAsync(
            new NovoEventoProvedor(
                Guid.NewGuid(), provedor,
                ChaveRejeitada(
                    provedor, idEvento, idRecurso, tipo,
                    assinatura),
                idEvento, idRecurso, tipo,
                AssinaturaValida: false,
                cobranca?.IdCliente, cobranca?.Id,
                cobranca?.Ambiente,
                EstadoProvedor: null,
                ValorCobrancaProvedorCentavos: null,
                ValorPagoCentavos: null,
                IdTransacaoProvedor: null,
                Resultado: "rejeitado",
                Motivo: motivo),
            cobranca,
            tipoTrilha: "webhook_provedor_rejeitado",
            descricao,
            ct);
        return new WebhookProvedorResultado(
            ResultadoWebhookProvedor.Rejeitado, motivo);
    }

    // Evento + último webhook + trilha na mesma
    // transação (rejeitado e consulta que falhou: sem
    // efeito na cobrança). Duplicado não toca
    // em nada além da tentativa de inserção: o
    // efeito já aconteceu na primeira entrega.
    private async Task<ResultadoInsercaoEventoProvedor>
        GravarEventoAsync(
            NovoEventoProvedor evento,
            LinhaCobrancaPix? cobranca,
            string tipoTrilha, string descricao,
            CancellationToken ct)
    {
        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            var insercao = await _eventos.InserirEventoAsync(
                uow.Connection, uow.Transaction, evento, ct);
            if (insercao.Insercao
                    != InsercaoEventoProvedor.Duplicado
                && cobranca is not null)
            {
                if (evento.AssinaturaValida)
                {
                    await _eventos.MarcarUltimoWebhookAsync(
                        uow.Connection, uow.Transaction,
                        cobranca.IdCliente, ct);
                }
                await _contratos
                    .InserirEventoTrilhaTituloAsync(
                        uow.Connection, uow.Transaction,
                        cobranca.ContratoId,
                        cobranca.TituloId,
                        tipoTrilha, descricao,
                        atorUsuarioId: null,
                        JsonSerializer.Serialize(new
                        {
                            Origem = "automática",
                            EventoProvedorId = insercao.EventoId,
                            evento.Provedor,
                            evento.IdEventoProvedor,
                            evento.IdRecursoProvedor,
                            evento.Tipo,
                            evento.AssinaturaValida,
                            evento.Resultado,
                            evento.Motivo,
                            evento.EstadoProvedor,
                            evento.ValorPagoCentavos,
                            evento.IdTransacaoProvedor,
                            CobrancaPixId = cobranca.Id,
                            cobranca.Referencia,
                            cobranca.Ambiente,
                        }),
                        "sistema",
                        ct);
            }
            await uow.CommitAsync(ct);
            return insercao;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    // Chave do evento válido: id do evento do
    // provedor quando ele manda; senão recurso +
    // tipo + instante da assinatura — reentrega da
    // mesma notificação repete a chave, notificação
    // nova sobre o mesmo recurso gera outra.
    private static string ChaveValida(
        string provedor, string? idEvento, string idRecurso,
        string? tipo, string? assinatura) =>
        idEvento is not null
            ? provedor + ":evento:" + idEvento
            : provedor + ":recurso:" + idRecurso + ":"
                + (tipo ?? "sem-tipo") + ":"
                + (InstanteAssinatura(assinatura) ?? "sem-ts");

    // Chave do rejeitado leva a assinatura no hash:
    // tentativa forjada não consome a chave do
    // evento legítimo, e repetir a mesma forjada
    // não enche a tabela.
    private static string ChaveRejeitada(
        string provedor, string? idEvento, string? idRecurso,
        string? tipo, string? assinatura)
    {
        var material = string.Join(
            "|",
            provedor,
            idEvento ?? string.Empty,
            idRecurso ?? string.Empty,
            tipo ?? string.Empty,
            assinatura ?? string.Empty);
        var hash = Convert.ToHexString(
            SHA256.HashData(
                Encoding.UTF8.GetBytes(material)))
            .ToLowerInvariant();
        return provedor + ":rejeitado:" + hash;
    }

    private static string? InstanteAssinatura(
        string? assinatura)
    {
        if (string.IsNullOrWhiteSpace(assinatura))
            return null;
        foreach (var parte in assinatura.Split(','))
        {
            var igual = parte.IndexOf(
                '=', StringComparison.Ordinal);
            if (igual <= 0)
                continue;
            if (parte[..igual].Trim() == "ts")
                return Limpar(parte[(igual + 1)..], 30);
        }
        return null;
    }

    private static string? Limpar(string? texto, int maximo)
    {
        if (string.IsNullOrWhiteSpace(texto))
            return null;
        var limpo = texto.Trim();
        return limpo.Length > maximo
            ? limpo[..maximo]
            : limpo;
    }
}
