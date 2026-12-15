using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Pedido de conciliação de uma cobrança Pix (Fase 4,
/// tarefa 4.5): a cobrança nossa e o detalhe consultado
/// na API do provedor — valor, estado e transação nunca
/// vêm do corpo do webhook (G4). Fonte diz quem chamou
/// ("webhook" hoje, conferência periódica na 4.6) e vai
/// para a trilha; a decisão é a mesma nos dois caminhos.
/// </summary>
public sealed record PedidoConciliacaoPix(
    LinhaCobrancaPix Cobranca,
    CobrancaProvedor Detalhe,
    Guid? EventoProvedorId,
    string Fonte);

/// <summary>O que a conciliação decidiu fazer.</summary>
public enum DecisaoConciliacaoPix
{
    BaixaAutomatica,
    BaixaRevertida,
    Fila,
    Nada,
}

/// <summary>
/// Resultado da conciliação: a decisão, o resultado a
/// gravar no evento do provedor, o motivo quando foi
/// para a fila e a descrição para a trilha do webhook.
/// </summary>
public sealed record ResultadoConciliacaoPix(
    DecisaoConciliacaoPix Decisao,
    string ResultadoEvento,
    string? Motivo,
    string Descricao,
    Guid? BaixaId);

/// <summary>Porta da rotina de conciliação (tarefa 4.5).</summary>
public interface IConciliacaoPixService
{
    /// <summary>
    /// Concilia dentro da transação de quem chama:
    /// evento, baixa/estorno, fila, estado da cobrança
    /// e trilha gravam juntos ou nada grava. Repetir a
    /// mesma conciliação é no-op.
    /// </summary>
    Task<ResultadoConciliacaoPix> ConciliarAsync(
        IUnitOfWork uow, PedidoConciliacaoPix pedido,
        CancellationToken ct = default);
}

/// <summary>
/// Conciliação do Pix (Fase 4, tarefa 4.5, issue #300;
/// decisões G5/G6/G7 fechadas por Carlos em
/// 15/12/2026). Rotina única chamada pelo webhook hoje
/// e pela conferência periódica (4.6) depois: confere
/// valor e estado consultados no provedor e decide
/// baixa automática, reversão de estorno, fila manual
/// ou nada.
///
/// Baixa: pagamento confirmado com diferença de até
/// R$ 1,00 para menos ou para mais sobre o valor
/// fotografado da cobrança (G5, correção de Carlos)
/// baixa pelo mesmo caminho da baixa manual — valor
/// realmente recebido, decomposição juros → multa →
/// principal da composição fotografada (E3), diferença
/// absorvida registrada na baixa e na trilha, saldo
/// fechado sem resíduo nem crédito, forma Pix
/// automático, id da transação do provedor e origem
/// automática na trilha. Quitação estende a vigência
/// em exatamente 1 período pela política do contrato
/// (0.2) e o estágio reverte na leitura (E1), com a
/// confirmação aplicada encerrada na mesma transação.
/// Exemplo: cobrança de R$ 270,00 paga com R$ 269,90
/// ou R$ 270,50 baixa e quita; R$ 268,99 não baixa.
///
/// Não baixa e vai para a fila de conciliação (tela e
/// ações são a 4.7; aqui o registro com motivo):
/// divergência acima de R$ 1,00, pagamento duplicado,
/// paga após cobrança expirada/cancelada (G1: sem
/// reemissão, acerto manual), título já
/// baixado/cancelado/renegociado, contrato cancelado,
/// saldo que não confere mais com a fotografia,
/// ambiente da cobrança diferente do ambiente ativo
/// do vendedor (G7: cobrança de teste antiga, depois
/// da virada para produção, nunca baixa título — e o
/// contrário também não; pagamento de teste baixa
/// enquanto o vendedor está no ambiente de teste) e
/// módulo financeiro desligado (o registro do webhook
/// nunca é bloqueado, mas o efeito espera o vendedor
/// na fila — dinheiro recebido não some).
///
/// Estorno confirmado pelo provedor (G6, correção de
/// Carlos) reverte a baixa automaticamente:
/// lançamento de estorno espelhando valor,
/// decomposição e diferença, vigência e estágio
/// recalculados, item visível na fila como já
/// revertido. A reversão só desfaz a nossa baixa, por
/// isso não é barrada por troca de ambiente nem por
/// módulo desligado. A plataforma nunca movimenta
/// dinheiro — quem devolve é o vendedor, na conta
/// dele. Estorno sem baixa automática correspondente
/// vai para a fila pendente.
///
/// Repetir sem duplicar: a linha da cobrança é travada
/// na transação, a baixa já gravada da mesma transação
/// do provedor torna a repetição no-op e o índice
/// único (título, id da transação) da V012/V029 é a
/// última trava no banco.
/// </summary>
public sealed class ConciliacaoPixService
    : IConciliacaoPixService
{
    // Tolerância da decisão G5: até R$ 1,00 para menos
    // ou para mais baixa automático e quita.
    internal const long ToleranciaCentavos = 100;

    private static readonly string[] OrigemPendente =
        ["pendente"];
    private static readonly string[] OrigemPendentePaga =
        ["pendente", "paga"];
    private static readonly string[] OrigemEstorno =
        ["pendente", "paga", "divergente"];

    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly IConciliacaoPixRepository _conciliacao;

    public ConciliacaoPixService(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais,
        IConciliacaoPixRepository conciliacao)
    {
        _contratos = contratos;
        _credenciais = credenciais;
        _conciliacao = conciliacao;
    }

    public async Task<ResultadoConciliacaoPix> ConciliarAsync(
        IUnitOfWork uow, PedidoConciliacaoPix pedido,
        CancellationToken ct = default)
    {
        var cobranca = await _conciliacao.TravarCobrancaAsync(
                uow.Connection, uow.Transaction,
                pedido.Cobranca.Id, ct)
            ?? pedido.Cobranca;
        var detalhe = pedido.Detalhe;

        if (!string.Equals(
                detalhe.IdProvedor, cobranca.IdProvedor,
                StringComparison.Ordinal)
            || !string.Equals(
                detalhe.Referencia, cobranca.Referencia,
                StringComparison.Ordinal))
        {
            return Nada(
                "aguardando_conciliacao",
                "referencia_divergente",
                "Pagamento consultado no provedor não " +
                "confere com a nossa referência: nenhum " +
                "estado mudou, fica para a conciliação.");
        }

        return detalhe.Estado switch
        {
            EstadoCobrancaProvedor.Paga => await PagaAsync(
                uow, pedido, cobranca, ct),
            EstadoCobrancaProvedor.Estornada =>
                await EstornadaAsync(
                    uow, pedido, cobranca, ct),
            EstadoCobrancaProvedor.Expirada
                or EstadoCobrancaProvedor.Cancelada =>
                await EncerradaNoProvedorAsync(
                    uow, cobranca, detalhe, ct),
            EstadoCobrancaProvedor.Pendente => Nada(
                "sem_pagamento", null,
                "Cobrança segue pendente no provedor: " +
                "nenhum pagamento a conciliar."),
            _ => Nada(
                "estado_desconhecido",
                "estado_desconhecido_do_provedor",
                "Estado do provedor não reconhecido: " +
                "nenhum estado mudou, fica registrado " +
                "para diagnóstico."),
        };
    }

    private async Task<ResultadoConciliacaoPix> PagaAsync(
        IUnitOfWork uow, PedidoConciliacaoPix pedido,
        LinhaCobrancaPix cobranca, CancellationToken ct)
    {
        var detalhe = pedido.Detalhe;
        var valorPago = detalhe.ValorPagoCentavos;
        var idTransacao = Limpar(detalhe.IdTransacao, 120);

        // Repetição da mesma transação já baixada:
        // no-op, mesmo com evento novo do provedor.
        if (idTransacao is not null)
        {
            var jaBaixada = await _conciliacao
                .BuscarBaixaPorTransacaoAsync(
                    uow.Connection, uow.Transaction,
                    cobranca.TituloId, idTransacao, ct);
            if (jaBaixada is not null)
            {
                return Nada(
                    "duplicado", "transacao_ja_baixada",
                    "Pagamento já baixado automaticamente " +
                    "antes: repetição sem duplicar a baixa.",
                    jaBaixada.Id);
            }
        }

        if (cobranca.Estado is "expirada" or "cancelada"
            or "estornada")
        {
            return await FilaAsync(
                uow, pedido, cobranca,
                "paga_apos_encerramento",
                "Provedor confirmou pagamento de cobrança " +
                "já encerrada aqui (" + cobranca.Estado +
                "): não baixa direto, fica na fila de " +
                "conciliação para o vendedor decidir (G1).",
                novoEstadoCobranca: null, "aguardando_conciliacao", ct);
        }
        if (cobranca.Estado == "divergente")
        {
            return Nada(
                "aguardando_conciliacao", "ja_na_fila",
                "Cobrança já está na fila de conciliação: " +
                "pagamento repetido não duplica o item.");
        }
        if (cobranca.Estado == "paga")
        {
            return await FilaAsync(
                uow, pedido, cobranca,
                "pagamento_duplicado",
                "Segundo pagamento confirmado para " +
                "cobrança já paga: não baixa de novo, " +
                "fica na fila de conciliação (G5).",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }
        if (valorPago is null or <= 0)
        {
            return await FilaAsync(
                uow, pedido, cobranca,
                "valor_pago_ausente",
                "Provedor confirmou pagamento sem valor " +
                "pago consultável: não baixa no escuro, " +
                "fica na fila de conciliação.",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }
        if (!await _contratos.ModuloFinanceiroAtivoAsync(
                cobranca.IdCliente, ct))
        {
            return await FilaAsync(
                uow, pedido, cobranca,
                "modulo_financeiro_desligado",
                "Pagamento confirmado com o módulo " +
                "financeiro desligado: registrado e na " +
                "fila de conciliação, sem baixa " +
                "automática enquanto o módulo estiver " +
                "desligado.",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }

        // G7: um ambiente ativo por vendedor. Cobrança
        // de ambiente diferente do ativo (teste antiga
        // depois da virada, ou produção com o vendedor
        // de volta em teste) nunca baixa título.
        var status = await _credenciais.ObterStatusAsync(
            cobranca.IdCliente, ct);
        if (!string.Equals(
                status.AmbienteAtivo, cobranca.Ambiente,
                StringComparison.Ordinal))
        {
            return await FilaAsync(
                uow, pedido, cobranca,
                "ambiente_divergente",
                "Pagamento de cobrança do ambiente " +
                cobranca.Ambiente + " com o vendedor no " +
                "ambiente " +
                (status.AmbienteAtivo ?? "sem ambiente ativo") +
                ": teste e produção não se misturam " +
                "(G7), fica na fila de conciliação.",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }

        var diferenca = cobranca.ValorCentavos
            - valorPago.Value;
        if (Math.Abs(diferenca) > ToleranciaCentavos)
        {
            return await FilaAsync(
                uow, pedido, cobranca,
                "valor_divergente",
                "Pagamento de " +
                RecalculoVigencia.FormatarReais(
                    valorPago.Value) +
                " numa cobrança de " +
                RecalculoVigencia.FormatarReais(
                    cobranca.ValorCentavos) +
                ": diferença acima da tolerância de " +
                "R$ 1,00 (G5), não baixa e fica na fila " +
                "de conciliação.",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }

        var titulo = await _contratos
            .BuscarTituloDoVendedorAsync(
                cobranca.IdCliente, cobranca.TituloId, ct);
        if (titulo is null)
        {
            return await FilaAsync(
                uow, pedido, cobranca, "saldo_divergente",
                "Título da cobrança não encontrado para " +
                "o vendedor: fica na fila de conciliação.",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }
        if (titulo.Status is "cancelado" or "renegociado"
            or "baixado")
        {
            var motivo = titulo.Status switch
            {
                "cancelado" => "titulo_cancelado",
                "renegociado" => "titulo_renegociado",
                _ => "titulo_ja_baixado",
            };
            return await FilaAsync(
                uow, pedido, cobranca, motivo,
                "Pagamento confirmado de título " +
                titulo.Status + " (" + titulo.Numero +
                "): não baixa direto, fica na fila de " +
                "conciliação (G5).",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }

        var contrato = await _contratos.BuscarPorIdAsync(
            cobranca.IdCliente, cobranca.ContratoId, ct);
        if (contrato is null)
        {
            return await FilaAsync(
                uow, pedido, cobranca, "saldo_divergente",
                "Contrato da cobrança não encontrado " +
                "para o vendedor: fica na fila de " +
                "conciliação.",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }
        if (contrato.Status == "cancelado")
        {
            return await FilaAsync(
                uow, pedido, cobranca, "contrato_cancelado",
                "Pagamento confirmado de contrato " +
                "cancelado: o cancelamento não reativa " +
                "por pagamento, fica na fila de " +
                "conciliação.",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }

        // A fotografia precisa continuar fechando o
        // saldo: parcial manual depois da criação da
        // cobrança muda o saldo e o Pix cheio vira
        // divergência, nunca baixa inventada.
        if (titulo.SaldoCentavos
            != cobranca.ValorPrincipalCentavos)
        {
            return await FilaAsync(
                uow, pedido, cobranca, "saldo_divergente",
                "Saldo de principal do título (" +
                RecalculoVigencia.FormatarReais(
                    titulo.SaldoCentavos) +
                ") não confere com o principal fotografado " +
                "na cobrança (" +
                RecalculoVigencia.FormatarReais(
                    cobranca.ValorPrincipalCentavos) +
                "): fica na fila de conciliação.",
                novoEstadoCobranca: "divergente", "aguardando_conciliacao", ct);
        }

        return await BaixarAsync(
            uow, pedido, cobranca, titulo.Numero,
            contrato, valorPago.Value, diferenca,
            idTransacao, ct);
    }

    private async Task<ResultadoConciliacaoPix> BaixarAsync(
        IUnitOfWork uow, PedidoConciliacaoPix pedido,
        LinhaCobrancaPix cobranca, int tituloNumero,
        ContratoDetalheResult contrato,
        long valorPago, long diferenca,
        string? idTransacao, CancellationToken ct)
    {
        var detalhe = pedido.Detalhe;
        // Data da baixa é o "hoje" em America/Sao_Paulo
        // (decisão E7), a mesma referência da régua: o
        // provedor confirma o pagamento agora e a
        // consulta não traz a data em que ele entrou.
        var dataBaixa = ReguaInadimplencia.DataReferencia(
            DateTimeOffset.UtcNow);
        var baixaId = await _contratos.InserirBaixaAsync(
            uow.Connection, uow.Transaction,
            cobranca.TituloId, "baixa", valorPago,
            dataBaixa, "pix_automatico", "automatica",
            "Baixa automática do Pix confirmado pelo " +
            "provedor (conciliação, origem automática).",
            registradoPor: null, estornoDeId: null,
            cobranca.ValorJurosCentavos,
            cobranca.ValorMultaCentavos,
            cobranca.ValorPrincipalCentavos,
            idTransacao, diferenca, ct);

        var dadosDepois = JsonSerializer.Serialize(new
        {
            Origem = "automática",
            pedido.Fonte,
            pedido.EventoProvedorId,
            BaixaId = baixaId,
            TituloNumero = tituloNumero,
            CobrancaPixId = cobranca.Id,
            cobranca.Referencia,
            cobranca.Ambiente,
            ValorCobrancaCentavos = cobranca.ValorCentavos,
            ValorPagoCentavos = valorPago,
            DiferencaToleranciaCentavos = diferenca,
            AbateuJurosCentavos =
                cobranca.ValorJurosCentavos,
            AbateuMultaCentavos =
                cobranca.ValorMultaCentavos,
            AbateuPrincipalCentavos =
                cobranca.ValorPrincipalCentavos,
            IdTransacaoProvedor = idTransacao,
            DataBaixa = dataBaixa.ToString(
                "yyyy-MM-dd", CultureInfo.InvariantCulture),
        });
        var descricaoBaixa =
            "Baixa automática de " +
            RecalculoVigencia.FormatarReais(valorPago) +
            " no título " + tituloNumero +
            " (Pix automático, pagamento confirmado pelo " +
            "provedor, origem automática)." +
            (diferenca == 0
                ? string.Empty
                : " Diferença de " +
                  RecalculoVigencia.FormatarReais(
                      Math.Abs(diferenca)) +
                  (diferenca > 0
                      ? " a menos"
                      : " a mais") +
                  " dentro da tolerância de R$ 1,00 " +
                  "absorvida e registrada (G5): saldo " +
                  "fechado, sem resíduo nem crédito.");
        await _contratos.InserirEventoTrilhaTituloAsync(
            uow.Connection, uow.Transaction,
            cobranca.ContratoId, cobranca.TituloId,
            "baixa_automatica", descricaoBaixa,
            atorUsuarioId: null, dadosDepois,
            "sistema", ct);
        await _contratos.InserirEventoTrilhaTituloAsync(
            uow.Connection, uow.Transaction,
            cobranca.ContratoId, cobranca.TituloId,
            "quitacao",
            "Título " + tituloNumero + " quitado.",
            atorUsuarioId: null, dadosDepois,
            "sistema", ct);

        await RecalculoVigencia
            .EncerrarConfirmacaoSeBaixaReverteuAsync(
                _contratos, uow, cobranca.IdCliente,
                cobranca.ContratoId, baixaId,
                atorUsuarioId: null, "sistema", ct);
        await RecalculoVigencia.RecalcularAsync(
            _contratos, uow, contrato,
            atorUsuarioId: null, ct);
        await _conciliacao.AtualizarEstadoCobrancaAsync(
            uow.Connection, uow.Transaction, cobranca.Id,
            "paga", OrigemPendente,
            Limpar(detalhe.StatusProvedor, 60),
            Limpar(detalhe.DetalheStatusProvedor, 200),
            ct);

        return new ResultadoConciliacaoPix(
            DecisaoConciliacaoPix.BaixaAutomatica,
            "baixa_automatica", null,
            "Provedor confirmou o pagamento e a baixa " +
            "automática quitou o título " + tituloNumero +
            ", estendendo a vigência em 1 período " +
            "(origem automática).",
            baixaId);
    }

    private async Task<ResultadoConciliacaoPix>
        EstornadaAsync(
            IUnitOfWork uow, PedidoConciliacaoPix pedido,
            LinhaCobrancaPix cobranca, CancellationToken ct)
    {
        var detalhe = pedido.Detalhe;
        var idTransacao = Limpar(detalhe.IdTransacao, 120);
        var baixa = idTransacao is null
            ? null
            : await _conciliacao
                .BuscarBaixaPorTransacaoAsync(
                    uow.Connection, uow.Transaction,
                    cobranca.TituloId, idTransacao, ct);
        if (baixa is null)
        {
            return await FilaAsync(
                uow, pedido, cobranca,
                "estorno_sem_baixa_automatica",
                "Provedor confirmou estorno/devolução " +
                "sem baixa automática correspondente: " +
                "fica na fila de conciliação para o " +
                "vendedor ver (G6). A plataforma nunca " +
                "movimenta dinheiro.",
                novoEstadoCobranca:
                    cobranca.Estado == "pendente"
                        ? "divergente"
                        : null,
                "estorno_registrado", ct);
        }

        var estornoExistente = await _conciliacao
            .BuscarEstornoDaBaixaAsync(
                uow.Connection, uow.Transaction,
                baixa.Id, ct);
        if (estornoExistente is not null)
        {
            return Nada(
                "duplicado", "estorno_ja_revertido",
                "Estorno já revertido automaticamente " +
                "antes: repetição sem reverter de novo.",
                estornoExistente.Id);
        }

        var titulo = await _contratos
            .BuscarTituloDoVendedorAsync(
                cobranca.IdCliente, cobranca.TituloId, ct);
        if (titulo?.Status == "renegociado")
        {
            return await FilaAsync(
                uow, pedido, cobranca, "titulo_renegociado",
                "Estorno confirmado de título depois " +
                "renegociado: reverter reabriria o " +
                "original por trás do acordo, fica na " +
                "fila de conciliação (G6).",
                novoEstadoCobranca: "divergente",
                "estorno_registrado", ct);
        }

        var contrato = await _contratos.BuscarPorIdAsync(
            cobranca.IdCliente, cobranca.ContratoId, ct);
        if (contrato is null)
        {
            return await FilaAsync(
                uow, pedido, cobranca,
                "estorno_sem_baixa_automatica",
                "Estorno confirmado, mas o contrato da " +
                "cobrança não foi encontrado: fica na " +
                "fila de conciliação (G6).",
                novoEstadoCobranca: null,
                "estorno_registrado", ct);
        }

        var dataEstorno = ReguaInadimplencia.DataReferencia(
            DateTimeOffset.UtcNow);
        var estornoId = await _contratos.InserirBaixaAsync(
            uow.Connection, uow.Transaction,
            cobranca.TituloId, "estorno",
            -baixa.ValorCentavos, dataEstorno,
            baixa.FormaRecebimento ?? "pix_automatico",
            "automatica",
            "Estorno confirmado pelo provedor: baixa " +
            "automática revertida (G6). A plataforma " +
            "nunca movimenta dinheiro.",
            registradoPor: null, estornoDeId: baixa.Id,
            baixa.ValorJurosCentavos,
            baixa.ValorMultaCentavos,
            baixa.ValorPrincipalCentavos,
            idTransacao ?? baixa.IdTransacaoProvedor,
            baixa.DiferencaToleranciaCentavos, ct);

        var dadosDepois = JsonSerializer.Serialize(new
        {
            Origem = "automática",
            pedido.Fonte,
            pedido.EventoProvedorId,
            EstornoId = estornoId,
            BaixaOriginalId = baixa.Id,
            TituloNumero = titulo?.Numero,
            CobrancaPixId = cobranca.Id,
            cobranca.Referencia,
            cobranca.Ambiente,
            ValorRevertidoCentavos = baixa.ValorCentavos,
            DiferencaToleranciaCentavos =
                baixa.DiferencaToleranciaCentavos,
            IdTransacaoProvedor =
                idTransacao ?? baixa.IdTransacaoProvedor,
            DataEstorno = dataEstorno.ToString(
                "yyyy-MM-dd", CultureInfo.InvariantCulture),
        });
        await _contratos.InserirEventoTrilhaTituloAsync(
            uow.Connection, uow.Transaction,
            cobranca.ContratoId, cobranca.TituloId,
            "baixa_revertida_automatica",
            "Estorno de " +
            RecalculoVigencia.FormatarReais(
                baixa.ValorCentavos) +
            " confirmado pelo provedor: baixa automática " +
            "revertida, vigência e estágio recalculados " +
            "(G6, origem automática).",
            atorUsuarioId: null, dadosDepois,
            "sistema", ct);

        await RecalculoVigencia.RecalcularAsync(
            _contratos, uow, contrato,
            atorUsuarioId: null, ct);
        await _conciliacao.AtualizarEstadoCobrancaAsync(
            uow.Connection, uow.Transaction, cobranca.Id,
            "estornada",
            OrigemEstorno,
            Limpar(detalhe.StatusProvedor, 60),
            Limpar(detalhe.DetalheStatusProvedor, 200),
            ct);

        // Item já revertido, para o vendedor ver (G6):
        // entra resolvido, sem precisar clicar.
        await _conciliacao.InserirItemFilaAsync(
            uow.Connection, uow.Transaction,
            new NovoItemFilaConciliacao(
                Guid.NewGuid(), cobranca.IdCliente,
                cobranca.Id, cobranca.ContratoId,
                cobranca.TituloId, pedido.EventoProvedorId,
                "mercado_pago", cobranca.Ambiente,
                "estorno_confirmado",
                "revertida_automaticamente",
                cobranca.ValorCentavos,
                detalhe.ValorPagoCentavos
                    ?? baixa.ValorCentavos,
                idTransacao ?? baixa.IdTransacaoProvedor,
                baixa.Id),
            ct);

        return new ResultadoConciliacaoPix(
            DecisaoConciliacaoPix.BaixaRevertida,
            "baixa_revertida_automatica", null,
            "Provedor confirmou o estorno e a baixa " +
            "automática foi revertida: vigência e " +
            "estágio recalculados (G6, origem " +
            "automática).",
            estornoId);
    }

    private async Task<ResultadoConciliacaoPix>
        EncerradaNoProvedorAsync(
            IUnitOfWork uow, LinhaCobrancaPix cobranca,
            CobrancaProvedor detalhe, CancellationToken ct)
    {
        var novoEstado =
            detalhe.Estado == EstadoCobrancaProvedor.Expirada
                ? "expirada"
                : "cancelada";
        if (cobranca.Estado != "pendente")
        {
            return Nada(
                "sem_pagamento", "evento_apos_encerramento",
                "Evento fora de ordem: cobrança já " +
                "encerrada aqui (" + cobranca.Estado +
                ") não regride.");
        }
        await _conciliacao.AtualizarEstadoCobrancaAsync(
            uow.Connection, uow.Transaction, cobranca.Id,
            novoEstado, OrigemPendente,
            Limpar(detalhe.StatusProvedor, 60),
            Limpar(detalhe.DetalheStatusProvedor, 200),
            ct);
        return Nada(
            novoEstado, null,
            novoEstado == "expirada"
                ? "Cobrança Pix expirou no provedor sem " +
                  "pagamento (G1: sem reemissão, acerto " +
                  "manual)."
                : "Cobrança Pix cancelada no provedor.");
    }

    private async Task<ResultadoConciliacaoPix> FilaAsync(
        IUnitOfWork uow, PedidoConciliacaoPix pedido,
        LinhaCobrancaPix cobranca, string motivo,
        string descricao, string? novoEstadoCobranca,
        string resultadoEvento, CancellationToken ct)
    {
        var detalhe = pedido.Detalhe;
        var inseriu = await _conciliacao.InserirItemFilaAsync(
            uow.Connection, uow.Transaction,
            new NovoItemFilaConciliacao(
                Guid.NewGuid(), cobranca.IdCliente,
                cobranca.Id, cobranca.ContratoId,
                cobranca.TituloId, pedido.EventoProvedorId,
                "mercado_pago", cobranca.Ambiente, motivo,
                "pendente", cobranca.ValorCentavos,
                detalhe.ValorPagoCentavos,
                Limpar(detalhe.IdTransacao, 120), null),
            ct);
        if (novoEstadoCobranca is not null)
        {
            await _conciliacao.AtualizarEstadoCobrancaAsync(
                uow.Connection, uow.Transaction,
                cobranca.Id, novoEstadoCobranca,
                OrigemPendentePaga,
                Limpar(detalhe.StatusProvedor, 60),
                Limpar(detalhe.DetalheStatusProvedor, 200),
                ct);
        }
        if (inseriu)
        {
            await _contratos.InserirEventoTrilhaTituloAsync(
                uow.Connection, uow.Transaction,
                cobranca.ContratoId, cobranca.TituloId,
                "divergencia_conciliacao", descricao,
                atorUsuarioId: null,
                JsonSerializer.Serialize(new
                {
                    Origem = "automática",
                    pedido.Fonte,
                    pedido.EventoProvedorId,
                    CobrancaPixId = cobranca.Id,
                    cobranca.Referencia,
                    cobranca.Ambiente,
                    Motivo = motivo,
                    ValorEsperadoCentavos =
                        cobranca.ValorCentavos,
                    detalhe.ValorPagoCentavos,
                    IdTransacaoProvedor =
                        Limpar(detalhe.IdTransacao, 120),
                }),
                "sistema", ct);
        }
        return new ResultadoConciliacaoPix(
            DecisaoConciliacaoPix.Fila, resultadoEvento,
            motivo, descricao, null);
    }

    private static ResultadoConciliacaoPix Nada(
        string resultadoEvento, string? motivo,
        string descricao, Guid? baixaId = null) =>
        new(DecisaoConciliacaoPix.Nada, resultadoEvento,
            motivo, descricao, baixaId);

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
