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
/// Fronteira: 4.4 registra, valida e atualiza o
/// estado da cobrança (paga fica
/// 'paga_aguardando_baixa'). Baixa automática com a
/// tolerância de R$ 1,00 (G5), reversão de estorno
/// (G6) e fila de divergências são as tarefas
/// 4.5/4.7 — o critério da issue ("mesmo evento 2
/// vezes baixa 1 vez só") se fecha lá, sobre esta
/// trava. Módulo financeiro desligado não bloqueia
/// o registro: dinheiro que entrou na conta do
/// vendedor não pode sumir porque a flag desligou;
/// quem decide o efeito é a conciliação. Nenhuma
/// credencial entra em evento, trilha ou log.
/// </summary>
public sealed class WebhookProvedorService
    : IWebhookProvedorService
{
    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly IEventoProvedorRepository _eventos;
    private readonly IProtetorCredencialProvedor _protetor;
    private readonly IProvedorPix _provedor;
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
        Func<IUnitOfWork> uowFactory,
        ILogger<WebhookProvedorService> logger)
    {
        _contratos = contratos;
        _credenciais = credenciais;
        _eventos = eventos;
        _protetor = protetor;
        _provedor = provedor;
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
            return insercao == InsercaoEventoProvedor.Duplicado
                ? new WebhookProvedorResultado(
                    ResultadoWebhookProvedor.Duplicado, null)
                : new WebhookProvedorResultado(
                    ResultadoWebhookProvedor.ConsultaFalhou,
                    "consulta_ao_provedor_falhou");
        }

        var detalhe = consulta.Valor;
        var (resultado, novoEstado, motivoEvento, descricao) =
            Classificar(dona, detalhe);

        var gravacao = await GravarEventoAsync(
            new NovoEventoProvedor(
                Guid.NewGuid(), provedor,
                chave,
                idEvento, idRecurso, tipo,
                AssinaturaValida: true,
                dona.IdCliente, dona.Id, dona.Ambiente,
                detalhe.Estado.ToString(),
                detalhe.ValorCentavos,
                detalhe.ValorPagoCentavos,
                Limpar(detalhe.IdTransacao, 120),
                resultado,
                Limpar(motivoEvento, 500)),
            dona,
            tipoTrilha: "webhook_provedor_recebido",
            descricao,
            ct,
            novoEstado,
            detalhe.StatusProvedor,
            detalhe.DetalheStatusProvedor);

        return gravacao == InsercaoEventoProvedor.Duplicado
            ? new WebhookProvedorResultado(
                ResultadoWebhookProvedor.Duplicado, null)
            : new WebhookProvedorResultado(
                ResultadoWebhookProvedor.Aceito, null);
    }

    // Classifica o detalhe consultado sem baixar
    // título (4.5): estado da cobrança só avança a
    // partir de pendente; paga sobre cobrança já
    // encerrada, estorno e referência divergente
    // ficam registrados para a conciliação decidir.
    private static (string Resultado, string? NovoEstado,
        string? Motivo, string Descricao) Classificar(
        LinhaCobrancaPix dona, CobrancaProvedor detalhe)
    {
        if (!string.Equals(
                detalhe.IdProvedor, dona.IdProvedor,
                StringComparison.Ordinal)
            || !string.Equals(
                detalhe.Referencia, dona.Referencia,
                StringComparison.Ordinal))
        {
            return (
                "aguardando_conciliacao", null,
                "referencia_divergente",
                "Webhook válido, mas a cobrança " +
                "consultada no provedor não confere com " +
                "a nossa referência: nenhum estado " +
                "mudou, fica para a conciliação.");
        }

        return detalhe.Estado switch
        {
            EstadoCobrancaProvedor.Paga
                when dona.Estado == "pendente" => (
                    "paga_aguardando_baixa", "paga", null,
                    "Webhook válido: provedor confirmou o " +
                    "pagamento da cobrança Pix. A baixa " +
                    "automática é da conciliação (4.5)."),
            EstadoCobrancaProvedor.Paga => (
                "aguardando_conciliacao", null,
                "paga_apos_encerramento",
                "Webhook válido: provedor confirmou " +
                "pagamento de cobrança já encerrada " +
                "aqui (" + dona.Estado + "): nenhum " +
                "estado mudou, fica para a conciliação."),
            EstadoCobrancaProvedor.Expirada
                when dona.Estado == "pendente" => (
                    "expirada", "expirada", null,
                    "Webhook válido: cobrança Pix " +
                    "expirou no provedor sem pagamento " +
                    "(G1: sem reemissão, acerto manual)."),
            EstadoCobrancaProvedor.Cancelada
                when dona.Estado == "pendente" => (
                    "cancelada", "cancelada", null,
                    "Webhook válido: cobrança Pix " +
                    "cancelada no provedor."),
            EstadoCobrancaProvedor.Estornada => (
                "estorno_registrado", null, null,
                "Webhook válido: provedor confirmou " +
                "estorno/devolução. A reversão da " +
                "baixa é da conciliação (4.5, G6)."),
            EstadoCobrancaProvedor.Pendente => (
                "sem_pagamento", null, null,
                "Webhook válido sem pagamento: cobrança " +
                "segue pendente no provedor."),
            EstadoCobrancaProvedor.Expirada
                or EstadoCobrancaProvedor.Cancelada => (
                    "sem_pagamento", null,
                    "evento_apos_encerramento",
                    "Webhook válido fora de ordem: " +
                    "cobrança já encerrada aqui (" +
                    dona.Estado + ") não regride."),
            _ => (
                "estado_desconhecido", null,
                "estado_desconhecido_do_provedor",
                "Webhook válido com estado do provedor " +
                "não reconhecido: nenhum estado mudou, " +
                "fica registrado para diagnóstico."),
        };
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

    // Evento + estado da cobrança + último webhook +
    // trilha na mesma transação. Duplicado não toca
    // em nada além da tentativa de inserção: o
    // efeito já aconteceu na primeira entrega.
    private async Task<InsercaoEventoProvedor>
        GravarEventoAsync(
            NovoEventoProvedor evento,
            LinhaCobrancaPix? cobranca,
            string tipoTrilha, string descricao,
            CancellationToken ct,
            string? novoEstado = null,
            string? statusProvedor = null,
            string? detalheStatusProvedor = null)
    {
        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            var insercao = await _eventos.InserirEventoAsync(
                uow.Connection, uow.Transaction, evento, ct);
            if (insercao != InsercaoEventoProvedor.Duplicado
                && cobranca is not null)
            {
                if (novoEstado is not null)
                {
                    await _eventos
                        .AtualizarEstadoCobrancaAsync(
                            uow.Connection, uow.Transaction,
                            cobranca.Id, novoEstado,
                            Limpar(statusProvedor, 60),
                            Limpar(detalheStatusProvedor, 200),
                            ct);
                }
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
                            EventoProvedorId = evento.Id,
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
