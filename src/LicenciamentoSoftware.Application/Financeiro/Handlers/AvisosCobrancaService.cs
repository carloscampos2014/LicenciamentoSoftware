using System.Globalization;
using System.Net;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Resumo de uma rodada dos avisos automáticos de
/// cobrança (tarefa 3.3): contratos varridos, avisos
/// enviados, falhas de envio registradas, supressões por
/// opt-out e falhas isoladas de contrato (o lote continua).
/// </summary>
public sealed record AvisosCobrancaResultado(
    int ContratosVarridos,
    int Enviados,
    int FalhasEnvio,
    int Suprimidos,
    int Falhas);

/// <summary>
/// Avisos automáticos de cobrança nos marcos fixos do job
/// da plataforma (Fase 3, tarefa 3.3, issue #292; decisões
/// F1/F3/F7 fechadas em 14/12/2026).
///
/// Automação da plataforma para TODOS os contratos do
/// módulo financeiro, assinatura ou compra única, sem
/// interruptor do vendedor e sem marco ligável/desligável
/// (F1 — a flag do módulo continua valendo: vendedor com
/// o módulo desligado não entra). Marcos por título:
/// 5 dias antes do vencimento, no vencimento, vencido
/// (1º dia de atraso), tolerância e antes da suspensão.
/// Todo aviso traz valor (atualizado com encargos quando
/// vencido, composição da E3), vencimento e a data exata
/// do próximo estágio, em texto fixo pt-BR (ambiguidade
/// A5), do SMTP da plataforma com nome
/// "&lt;Vendedor&gt; via LicenseManager" e responder-para
/// do vendedor (F3). Sem link público (F4): desde a
/// tarefa 3.5 a fatura completa vai em PDF anexado
/// ao aviso, gerado na hora da fotografia (F6);
/// título anterior à Fase 3 que ainda não tinha
/// fatura ganha a dele nesta emissão, uma a uma no
/// marco devido — nunca retroativo em massa, e
/// nunca aviso sem a fatura anexada.
///
/// Aviso prévio em dia útil (F7, leitura fechada da
/// issue #292): o marco "tolerancia" é tentado no último
/// dia útil antes do estágio restritivo (a data que a
/// detecção da 3.2 registra na transição,
/// DiaUtilAnteriorA) e o "antes_suspensao" é o aviso
/// formal tentado no último dia útil antes da suspensão,
/// já com o total atualizado e a data da suspensão.
/// Todos os avisos anteriores também anunciam a data
/// exata da restrição/suspensão. Falha de e-mail fica
/// registrada com motivo, aparece na Inadimplência, não
/// é reenviada em loop e NÃO adia o efeito do estágio —
/// quem adia efeito é só o adiamento da E7, se o
/// vendedor ligou. Um e-mail errado não vira imunidade.
///
/// Idempotência e sem rajada: unicidade
/// (título, marco, canal) no banco mais trava por
/// (título, marco) durante o envio — rodar o job duas
/// vezes, atrasado ou concorrente não duplica aviso.
/// Contrato que entra no regime no meio do atraso só
/// recebe o marco vigente: em tolerância, o vencido (ou
/// a tolerância, se a véspera do restrito já chegou); no
/// restrito, nada até a véspera útil da suspensão; já
/// suspenso, nenhum aviso retroativo fingindo ser
/// "antes da suspensão" — o vendedor vê na
/// Inadimplência. Opt-out do cliente final suprime o
/// envio com registro da supressão, nunca em silêncio.
///
/// A varredura é em lotes por cursor de id, sem carregar
/// a carteira inteira (VM com 951 MB). Cada aviso é uma
/// unidade própria: trava, envio e registro na sua
/// transação; falha isolada não derruba o lote. A data
/// de referência é o "hoje" em America/Sao_Paulo (E7) —
/// quem calcula é o job; aqui ela entra pronta, para o
/// teste ser determinístico e nunca enviar e-mail real.
/// </summary>
public sealed class AvisosCobrancaService
{
    private readonly IContratoRepository _repo;
    private readonly IEmailService _email;
    private readonly IGeradorFaturaPdf _geradorPdf;
    private readonly Func<IUnitOfWork> _uowFactory;
    private readonly ILogger<AvisosCobrancaService> _logger;
    private readonly int _tamanhoLote;
    private readonly CobrancaPixService? _cobrancasPix;

    private static readonly Action<ILogger, Guid, string, Exception?> _logFalhaContrato =
        LoggerMessage.Define<Guid, string>(LogLevel.Error,
            new EventId(1, "AvisosCobranca_FalhaContrato"),
            "[AvisosCobranca] Falha no contrato {ContratoId}: {Motivo}");

    private static readonly Action<ILogger, Guid, string, string, Exception?> _logAviso =
        LoggerMessage.Define<Guid, string, string>(LogLevel.Information,
            new EventId(2, "AvisosCobranca_Aviso"),
            "[AvisosCobranca] Contrato {ContratoId}: aviso '{Marco}' {Resultado}.");

    public AvisosCobrancaService(
        IContratoRepository repo,
        IEmailService email,
        IGeradorFaturaPdf geradorPdf,
        Func<IUnitOfWork> uowFactory,
        ILogger<AvisosCobrancaService> logger,
        int tamanhoLote = 100,
        CobrancaPixService? cobrancasPix = null)
    {
        if (tamanhoLote < 1)
            throw new ArgumentOutOfRangeException(
                nameof(tamanhoLote), "Lote deve ter ao menos 1 contrato.");
        _repo = repo;
        _email = email;
        _geradorPdf = geradorPdf;
        _uowFactory = uowFactory;
        _logger = logger;
        _tamanhoLote = tamanhoLote;
        _cobrancasPix = cobrancasPix;
    }

    public async Task<AvisosCobrancaResultado> ExecutarAsync(
        DateTime dataReferencia, CancellationToken ct = default)
    {
        var referencia = dataReferencia.Date;
        var varridos = 0;
        var enviados = 0;
        var falhasEnvio = 0;
        var suprimidos = 0;
        var falhas = 0;
        Guid? cursor = null;

        while (true)
        {
            var lote = await _repo.ListarContratosAvisosCobrancaAsync(
                referencia, cursor, _tamanhoLote, ct);
            if (lote.Count == 0)
                break;

            foreach (var candidato in lote)
            {
                ct.ThrowIfCancellationRequested();
                varridos++;
                try
                {
                    var rodada = await AvisarContratoAsync(
                        candidato, referencia, ct);
                    enviados += rodada.Enviados;
                    falhasEnvio += rodada.FalhasEnvio;
                    suprimidos += rodada.Suprimidos;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    falhas++;
                    _logFalhaContrato(
                        _logger, candidato.ContratoId, ex.Message, ex);
                }
            }

            cursor = lote[^1].ContratoId;
            if (lote.Count < _tamanhoLote)
                break;
        }

        return new AvisosCobrancaResultado(
            varridos, enviados, falhasEnvio, suprimidos, falhas);
    }

    private sealed record RodadaContrato(
        int Enviados, int FalhasEnvio, int Suprimidos);

    private async Task<RodadaContrato> AvisarContratoAsync(
        ContratoAvisoCobrancaResult candidato,
        DateTime referencia, CancellationToken ct)
    {
        var dados = await _repo.ObterDadosReguaAsync(
            candidato.IdCliente, candidato.ContratoId, ct);
        if (dados is null
            || dados.StatusContrato is "cancelado" or "encerrado")
        {
            return new RodadaContrato(0, 0, 0);
        }

        var envio = await _repo.ObterDadosAvisoAsync(
            candidato.IdCliente, candidato.ContratoId, ct);
        if (envio is null)
            return new RodadaContrato(0, 0, 0);

        var prazos = ReguaMontagem.Prazos(dados);
        var enviados = 0;
        var falhasEnvio = 0;
        var suprimidos = 0;

        foreach (var titulo in dados.TitulosAbertos
                     .OrderBy(t => t.Vencimento.Date)
                     .ThenBy(t => t.Numero))
        {
            var marco = MarcoVigente(titulo, prazos, referencia);
            if (marco is null)
                continue;

            var resultado = await AvisarTituloAsync(
                candidato, dados, envio, titulo, marco,
                referencia, ct);
            if (resultado == "enviado")
                enviados++;
            else if (resultado == "falhou")
                falhasEnvio++;
            else if (resultado == "suprimido")
                suprimidos++;
        }

        return new RodadaContrato(enviados, falhasEnvio, suprimidos);
    }

    /// <summary>
    /// Marco de aviso vigente do título na data de
    /// referência, ou null quando nenhum aviso é devido
    /// hoje. Só o marco vigente sai — entrar no regime no
    /// meio do atraso não gera rajada retroativa (spec
    /// 3.3). As datas de restrição e suspensão saem dos
    /// prazos gravados do contrato, nunca de constantes.
    /// </summary>
    internal static MarcoAviso? MarcoVigente(
        TituloAbertoRegua titulo, PrazosRegua prazos,
        DateTime referencia)
    {
        var vencimento = titulo.Vencimento.Date;
        var hoje = referencia.Date;
        var restritoEm = vencimento.AddDays(prazos.DiasCarencia + 1);
        var suspensaoEm = vencimento.AddDays(prazos.DiasAteSuspensao);

        if (hoje < vencimento.AddDays(-5))
            return null;
        if (hoje < vencimento)
        {
            return new MarcoAviso(
                "antes_vencimento", vencimento.AddDays(-5),
                1, vencimento.AddDays(1), restritoEm, suspensaoEm);
        }
        if (hoje == vencimento)
        {
            return new MarcoAviso(
                "vencimento", vencimento,
                1, vencimento.AddDays(1), restritoEm, suspensaoEm);
        }
        if (hoje < restritoEm)
        {
            // Tolerância: aviso prévio do restrito tentado
            // em dia útil antes dele (F7) — a mesma data
            // que a 3.2 registra na transição. Só existe
            // como marco próprio quando cai depois do
            // vencido; com carência curta, o próprio aviso
            // de vencido (e os anteriores) já anuncia a
            // data exata da restrição.
            var toleranciaEm =
                EstagioAplicadoRegua.DiaUtilAnteriorA(restritoEm);
            if (prazos.DiasCarencia >= 2
                && toleranciaEm > vencimento.AddDays(1)
                && hoje >= toleranciaEm)
            {
                return new MarcoAviso(
                    "tolerancia", toleranciaEm,
                    3, restritoEm, restritoEm, suspensaoEm);
            }
            return new MarcoAviso(
                "vencido", vencimento.AddDays(1),
                3, restritoEm, restritoEm, suspensaoEm);
        }
        if (hoje < suspensaoEm)
        {
            // Aviso formal antes da suspensão, tentado em
            // dia útil antes dela (F7). No restrito antes
            // dessa data, nada sai: o marco vigente é o
            // futuro aviso formal, sem rajada do passado.
            var avisoEm =
                EstagioAplicadoRegua.DiaUtilAnteriorA(suspensaoEm);
            var toleranciaEm =
                EstagioAplicadoRegua.DiaUtilAnteriorA(restritoEm);
            if (hoje >= avisoEm && avisoEm > toleranciaEm)
            {
                return new MarcoAviso(
                    "antes_suspensao", avisoEm,
                    4, suspensaoEm, restritoEm, suspensaoEm);
            }
            return null;
        }
        // Já suspenso/cancelado: nenhum aviso retroativo.
        return null;
    }

    internal sealed record MarcoAviso(
        string Marco,
        DateTime DataMarco,
        int ProximoEstagio,
        DateTime ProximoMarcoEm,
        DateTime RestritoEm,
        DateTime SuspensaoEm);

    private async Task<string?> AvisarTituloAsync(
        ContratoAvisoCobrancaResult candidato,
        DadosReguaContratoResult dados,
        DadosAvisoContratoResult envio,
        TituloAbertoRegua titulo,
        MarcoAviso marco,
        DateTime referencia, CancellationToken ct)
    {
        var composicao = ReguaMontagem.ComposicaoDe(
            dados, titulo, referencia);
        // Destinatário: e-mail de cobrança corrigido pelo
        // vendedor, senão o e-mail cadastrado (F3).
        var destinatario = (string.IsNullOrWhiteSpace(envio.EmailCobranca)
            ? envio.ClienteFinalEmail
            : envio.EmailCobranca)?.Trim();
        var valorCentavos = composicao.TotalDevidoCentavos;

        // Pix sincronizado antes do aviso (tarefa 4.3,
        // G1/G2): nova tentativa de criação se falhou,
        // QR no PDF só enquanto válido; aviso vencido
        // leva o PDF sem QR pagável, com o total
        // atualizado e o acerto manual. Fatura ainda
        // inexistente (título antigo) nasce na
        // transação do aviso e sai sem Pix desta vez —
        // o job diário cria a cobrança para o próximo
        // marco. Falha do provedor nunca segura o aviso.
        FaturaPdfPix? pix = null;
        if (_cobrancasPix is not null
            && !envio.AvisosOptOut
            && !string.IsNullOrWhiteSpace(destinatario))
        {
            var faturaExistente = await _repo
                .BuscarFaturaDoTituloAsync(
                    candidato.IdCliente, titulo.Id, ct);
            if (faturaExistente is not null)
            {
                pix = await _cobrancasPix.PrepararPdfAsync(
                    candidato.IdCliente, faturaExistente,
                    referencia, atorUsuarioId: null,
                    origemAutomatica: true, ct);
            }
        }

        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _repo.TravarAvisoCobrancaAsync(
                uow.Connection, uow.Transaction,
                titulo.Id, marco.Marco, ct);
            if (await _repo.ExisteAvisoCobrancaAsync(
                    uow.Connection, uow.Transaction,
                    titulo.Id, marco.Marco, ct))
            {
                await uow.RollbackAsync(ct);
                return null;
            }

            string resultado;
            string? motivo = null;
            FaturaResult? fatura = null;
            if (envio.AvisosOptOut)
            {
                resultado = "suprimido";
                motivo = "Cliente final com opt-out de avisos " +
                    "automáticos de cobrança registrado pelo vendedor.";
            }
            else if (string.IsNullOrWhiteSpace(destinatario))
            {
                resultado = "falhou";
                motivo = "Cliente final sem e-mail de cobrança " +
                    "cadastrado.";
            }
            else
            {
                try
                {
                    // Fatura do título na mesma transação
                    // do aviso (3.5/F4): título novo já
                    // tem a dele (3.4); título anterior à
                    // Fase 3 ganha a dele aqui, uma a uma
                    // no marco devido. Sem fatura, o
                    // aviso não sai pelado: falha
                    // registrada, sem loop (F7).
                    fatura = await _repo.EmitirFaturaAsync(
                        uow.Connection, uow.Transaction,
                        titulo.Id, null, "automática", ct);
                    if (fatura is null)
                    {
                        throw new InvalidOperationException(
                            "Fatura do título não encontrada " +
                            "para anexar ao aviso.");
                    }
                    var documento = _geradorPdf.Gerar(
                        fatura, referencia, pix);
                    await _email.EnviarCobrancaAsync(
                        MontarEmail(
                            dados, envio, titulo, marco,
                            composicao, destinatario,
                            fatura,
                            [new AnexoEmail(
                                documento.NomeArquivo,
                                "application/pdf",
                                documento.Conteudo)],
                            pix),
                        ct);
                    resultado = "enviado";
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Falha registrada com motivo, sem loop
                    // de reenvio e sem adiar o efeito (F7).
                    resultado = "falhou";
                    motivo = ResumirMotivo(ex);
                }
            }

            var registro = new AvisoCobrancaRegistro(
                candidato.IdCliente,
                candidato.ContratoId,
                titulo.Id,
                envio.ClienteFinalId,
                marco.Marco,
                destinatario ?? string.Empty,
                resultado,
                motivo,
                valorCentavos,
                titulo.Vencimento.Date,
                marco.DataMarco,
                referencia,
                marco.ProximoEstagio,
                marco.ProximoMarcoEm);
            var dadosDepois = JsonSerializer.Serialize(new
            {
                Origem = "automática",
                Marco = marco.Marco,
                Canal = "email",
                Destinatario = registro.Destinatario,
                Resultado = resultado,
                Motivo = motivo,
                TituloId = titulo.Id,
                ValorCentavos = valorCentavos,
                Vencimento = FormatarData(titulo.Vencimento),
                DataMarco = FormatarData(marco.DataMarco),
                DataReferencia = FormatarData(referencia),
                ProximoEstagio = marco.ProximoEstagio,
                ProximoMarcoEm = FormatarData(marco.ProximoMarcoEm),
                FaturaId = fatura?.Id,
                FaturaNumero = fatura?.Numero,
                AnexoPdf = resultado == "enviado",
            });
            var descricao = resultado switch
            {
                "enviado" =>
                    $"Aviso automático de cobrança '{marco.Marco}' " +
                    $"enviado por e-mail para {registro.Destinatario}: " +
                    $"{FormatarReais(valorCentavos)}, vencimento " +
                    $"{FormatarDataBr(titulo.Vencimento)}, próximo " +
                    $"estágio em {FormatarDataBr(marco.ProximoMarcoEm)}.",
                "suprimido" =>
                    $"Aviso automático de cobrança '{marco.Marco}' " +
                    "suprimido por opt-out do cliente final; " +
                    "nenhum e-mail enviado.",
                _ =>
                    $"Aviso automático de cobrança '{marco.Marco}' " +
                    $"falhou para {registro.Destinatario}: {motivo} " +
                    "O efeito do estágio não adia por falha de " +
                    "e-mail (F7); cabe ao vendedor cobrar pelo " +
                    "canal dele.",
            };

            var gravou = await _repo.RegistrarAvisoCobrancaAsync(
                uow.Connection, uow.Transaction, registro,
                descricao, dadosDepois, ct);
            if (gravou)
                await uow.CommitAsync(ct);
            else
                await uow.RollbackAsync(ct);
            if (!gravou)
                return null;

            _logAviso(
                _logger, candidato.ContratoId, marco.Marco,
                resultado, null);
            return resultado;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Texto fixo do aviso (ambiguidade A5), pt-BR, sem
    /// promessa que a régua não cumpre: valor (com a
    /// composição aberta quando vencido), vencimento,
    /// data exata do próximo estágio e, nos marcos de
    /// atraso, as datas da restrição e da suspensão.
    /// A fatura completa vai em PDF anexado (tarefa
    /// 3.5, decisão F4), sem link público e sem login.
    /// </summary>
    internal static EmailCobranca MontarEmail(
        DadosReguaContratoResult dados,
        DadosAvisoContratoResult envio,
        TituloAbertoRegua titulo,
        MarcoAviso marco,
        ComposicaoDevido composicao,
        string destinatario,
        FaturaResult fatura,
        IReadOnlyList<AnexoEmail> anexos,
        FaturaPdfPix? pix = null)
    {
        var vencimento = FormatarDataBr(titulo.Vencimento);
        var valor = FormatarReais(composicao.TotalDevidoCentavos);
        var vendedor = WebUtility.HtmlEncode(envio.VendedorNome);
        var cliente = WebUtility.HtmlEncode(
            envio.ClienteFinalNome ?? dados.ClienteNome ?? string.Empty);
        var aplicativo = string.IsNullOrWhiteSpace(envio.AplicativoTitulo)
            ? string.Empty
            : $" ({WebUtility.HtmlEncode(envio.AplicativoTitulo)})";

        var assunto = marco.Marco switch
        {
            "antes_vencimento" =>
                $"Cobrança vence em {vencimento} — {valor}",
            "vencimento" =>
                $"Cobrança vence hoje, {vencimento} — {valor}",
            "vencido" =>
                $"Cobrança vencida em {vencimento} — {valor} devidos",
            "tolerancia" =>
                "Aviso prévio: restrição em " +
                $"{FormatarDataBr(marco.RestritoEm)} — {valor} devidos",
            _ =>
                "Aviso formal: suspensão em " +
                $"{FormatarDataBr(marco.SuspensaoEm)} — {valor} devidos",
        };

        var abertura = marco.Marco switch
        {
            "antes_vencimento" =>
                $"Faltam 5 dias para o vencimento da cobrança " +
                $"do título nº {titulo.Numero}{aplicativo}.",
            "vencimento" =>
                $"A cobrança do título nº {titulo.Numero}" +
                $"{aplicativo} vence hoje.",
            "vencido" =>
                $"A cobrança do título nº {titulo.Numero}" +
                $"{aplicativo} venceu e está em atraso há " +
                $"{composicao.DiasAtraso} dia(s).",
            "tolerancia" =>
                $"A cobrança do título nº {titulo.Numero}" +
                $"{aplicativo} continua em atraso. Este é o " +
                "aviso prévio: sem pagamento, o acesso entra " +
                $"em restrição em {FormatarDataBr(marco.RestritoEm)}.",
            _ =>
                $"Aviso formal: a cobrança do título " +
                $"nº {titulo.Numero}{aplicativo} continua em " +
                "atraso e, sem pagamento, o acesso será " +
                $"suspenso em {FormatarDataBr(marco.SuspensaoEm)}.",
        };

        var composicaoHtml = composicao.DiasAtraso > 0
            ? "<p>Valor atualizado hoje: principal " +
              $"{FormatarReais(composicao.SaldoPrincipalCentavos)}" +
              $" + multa {FormatarReais(composicao.MultaCentavos)}" +
              $" + juros {FormatarReais(composicao.JurosCentavos)}" +
              $" = <strong>{valor}</strong>.</p>"
            : $"<p>Valor: <strong>{valor}</strong>.</p>";

        var corpo =
            $"<p>Olá, {cliente}.</p>" +
            $"<p>{abertura}</p>" +
            composicaoHtml +
            $"<p>Vencimento: {vencimento}. " +
            $"Próximo estágio da régua: " +
            $"{NomeEstagio(marco.ProximoEstagio)} em " +
            $"{FormatarDataBr(marco.ProximoMarcoEm)}.</p>" +
            (marco.Marco is "antes_vencimento" or "vencimento"
                ? "<p>Sem pagamento, a cobrança entra em " +
                  $"restrição em {FormatarDataBr(marco.RestritoEm)}" +
                  $" e em suspensão em " +
                  $"{FormatarDataBr(marco.SuspensaoEm)}.</p>"
                : marco.Marco == "antes_suspensao"
                    ? string.Empty
                    : "<p>Sem pagamento, a suspensão acontece " +
                      $"em {FormatarDataBr(marco.SuspensaoEm)}.</p>") +
            "<p>Após o vencimento incidem multa de " +
            $"{FormatarPercentual(dados.MultaPercentual)} e juros " +
            $"de {FormatarPercentual(dados.JurosMensalPercentual)} " +
            "ao mês sobre o saldo, conforme o contrato.</p>" +
            (pix?.Estado == "pagavel"
                ? "<p>Pagamento por Pix: o QR Code e o " +
                  "copia e cola estão no PDF anexado, " +
                  "válidos até o vencimento. Depois do " +
                  "vencimento o Pix expira e o acerto é " +
                  "manual com o vendedor.</p>"
                : pix?.Estado == "expirada"
                    ? "<p>O Pix expirou no vencimento: " +
                      "não pague por QR antigo. O acerto " +
                      "do total atualizado é manual, " +
                      "direto com o vendedor.</p>"
                    : string.Empty) +
            $"<p>A fatura {fatura.Numero} segue anexada " +
            "em PDF, completa, sem precisar de conta " +
            "ou login.</p>" +
            "<p>Se o pagamento já foi feito, desconsidere este " +
            "aviso. Para falar com quem cobra, responda este " +
            $"e-mail: ele chega para {vendedor}.</p>" +
            $"<p>{vendedor} via LicenseManager</p>";

        return new EmailCobranca(
            destinatario,
            assunto,
            corpo,
            $"{envio.VendedorNome} via LicenseManager",
            envio.VendedorEmail,
            anexos);
    }

    private static string NomeEstagio(int estagio) => estagio switch
    {
        1 => "vencido (estágio 1)",
        3 => "restrito (estágio 3)",
        4 => "suspenso (estágio 4)",
        _ => $"estágio {estagio}",
    };

    private static string ResumirMotivo(Exception ex)
    {
        var motivo = $"{ex.GetType().Name}: {ex.Message}";
        return motivo.Length <= 500 ? motivo : motivo[..500];
    }

    internal static string FormatarReais(long centavos)
    {
        var sinal = centavos < 0 ? "-" : string.Empty;
        var abs = Math.Abs(centavos);
        var reais = (abs / 100)
            .ToString("N0", CultureInfo.InvariantCulture)
            .Replace(",", ".", StringComparison.Ordinal);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{sinal}R$ {reais},{abs % 100:00}");
    }

    private static string FormatarPercentual(decimal percentual) =>
        percentual.ToString(
            "0.##", CultureInfo.InvariantCulture) + "%";

    private static string FormatarData(DateTime data) =>
        data.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string FormatarDataBr(DateTime data) =>
        data.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}
