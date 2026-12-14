namespace LicenciamentoSoftware.Application.Abstractions;

/// <summary>
/// Anexo de um e-mail de cobrança. A fatura em PDF entra
/// por aqui na tarefa 3.4 (decisão F4: PDF anexado, sem
/// link público) — o desenho já nasce com anexo para a
/// 3.4 não precisar redesenhar o envio da 3.3.
/// </summary>
public sealed record AnexoEmail(
    string NomeArquivo,
    string ContentType,
    ReadOnlyMemory<byte> Conteudo);

/// <summary>
/// E-mail de cobrança enviado pela plataforma em nome do
/// vendedor (Fase 3, tarefa 3.3, decisão F3): remetente
/// SMTP da plataforma, nome de exibição
/// "&lt;Vendedor&gt; via LicenseManager" e responder-para
/// no e-mail do vendedor. Anexos vazios nesta tarefa; a
/// fatura em PDF é anexada na 3.4.
/// </summary>
public sealed record EmailCobranca(
    string Destinatario,
    string Assunto,
    string CorpoHtml,
    string NomeRemetente,
    string? ResponderPara,
    IReadOnlyList<AnexoEmail> Anexos);

/// <summary>
/// Porta de saída para envio de e-mails.
/// Implementada na camada de Infrastructure via SMTP (MailKit).
/// </summary>
public interface IEmailService
{
    /// <summary>
    /// Envia um e-mail com corpo HTML.
    /// </summary>
    /// <param name="destinatario">Endereço de e-mail do destinatário.</param>
    /// <param name="assunto">Assunto do e-mail.</param>
    /// <param name="corpoHtml">Corpo do e-mail em HTML (já renderizado pelo TemplateRenderer).</param>
    Task EnviarAsync(
        string destinatario,
        string assunto,
        string corpoHtml,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Envia o aviso de cobrança com nome de exibição do
    /// vendedor, responder-para e anexos (F3/F4). A
    /// implementação padrão cai no envio simples para
    /// dublês de teste antigos; a de produção (SMTP)
    /// sobrescreve e falha alto quando o envio está
    /// desabilitado — aviso de cobrança nunca pode ser
    /// registrado como enviado sem ter saído (F7).
    /// </summary>
    Task EnviarCobrancaAsync(
        EmailCobranca email,
        CancellationToken cancellationToken = default)
        => EnviarAsync(
            email.Destinatario, email.Assunto, email.CorpoHtml,
            cancellationToken);
}
