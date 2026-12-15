namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Ambiente da credencial do provedor Pix (Fase 4,
/// decisão G7): um ambiente ativo por vendedor, teste
/// ou produção, com credenciais separadas. A mesma
/// chamada muda só pela credencial usada — cobrança de
/// teste nunca recebe dinheiro de verdade e nunca
/// baixa título de produção (a trava é da 4.5; aqui o
/// ambiente viaja junto da credencial).
/// </summary>
public enum AmbienteProvedor
{
    Teste,
    Producao,
}

/// <summary>
/// Estado da cobrança traduzido para a linguagem da
/// plataforma. Nenhum status cru do provedor vaza para
/// domínio, tela ou teste de regra — o texto original
/// fica guardado à parte, para diagnóstico.
/// </summary>
public enum EstadoCobrancaProvedor
{
    Pendente,
    Paga,
    Expirada,
    Cancelada,
    Estornada,
    Desconhecido,
}

/// <summary>
/// Tipo do erro traduzido do provedor. Falha de rede ou
/// do provedor nunca vira exceção crua na tela nem
/// derruba job (spec 4.1): quem chama recebe o erro
/// tipado e decide (G2: fatura e aviso saem mesmo sem
/// Pix).
/// </summary>
public enum TipoErroProvedor
{
    CredencialInvalida,
    RequisicaoInvalida,
    NaoEncontrada,
    ProvedorIndisponivel,
    TempoEsgotado,
    RespostaInvalida,
}

/// <summary>
/// Credencial do vendedor já descriptografada, só em
/// memória, no momento da chamada (o cadastro
/// criptografado é a tarefa 4.2, decisão G3). Nunca
/// registrar em log, trilha ou resposta de API.
/// </summary>
public sealed record CredencialProvedor(
    AmbienteProvedor Ambiente,
    string AccessToken,
    string? SegredoWebhook);

/// <summary>
/// Pedido de cobrança Pix. A referência é própria da
/// plataforma (liga provedor, título e fatura sem
/// depender de texto livre) e a chave de idempotência
/// faz repetir a chamada sem duplicar a cobrança.
/// A validade é o fim do vencimento (G1): vencido o
/// título, o Pix expira e o acerto é manual.
/// </summary>
public sealed record NovaCobrancaPix(
    string Referencia,
    long ValorCentavos,
    string EmailPagador,
    DateTimeOffset ValidadeAte,
    string Descricao,
    string ChaveIdempotencia);

/// <summary>
/// Cobrança como o provedor a conhece, traduzida.
/// ValorPagoCentavos é o que o provedor diz ter sido
/// pago (pode vir líquido de taxa — a conferência da
/// baixa é a tarefa 4.5, ambiguidade A5). CopiaECola é
/// a string EMV do QR; a imagem do QR no PDF é a 4.3.
/// </summary>
public sealed record CobrancaProvedor(
    string IdProvedor,
    string Referencia,
    EstadoCobrancaProvedor Estado,
    long ValorCentavos,
    long? ValorPagoCentavos,
    string? CopiaECola,
    string? QrCodeBase64,
    string? IdTransacao,
    DateTimeOffset? ValidadeAte,
    string? StatusProvedor,
    string? DetalheStatusProvedor);

/// <summary>
/// Erro traduzido do provedor, sem credencial e sem
/// corpo cru desnecessário: tipo para a regra decidir,
/// mensagem para a tela/trilha e código do provedor
/// quando ele informa um.
/// </summary>
public sealed record ErroProvedor(
    TipoErroProvedor Tipo,
    string Mensagem,
    int? CodigoHttp,
    string? CodigoProvedor);

/// <summary>
/// Resultado tipado de uma chamada ao provedor: ou o
/// valor, ou o erro traduzido. Cancelamento pedido por
/// quem chamou continua sendo exceção de cancelamento,
/// como no resto da plataforma.
/// </summary>
public sealed record ResultadoProvedor<T>(
    T? Valor,
    ErroProvedor? Erro)
{
    public bool Sucesso => Erro is null;
}

/// <summary>
/// Fábricas do <see cref="ResultadoProvedor{T}"/> fora
/// do tipo genérico (CA1000: membro estático em tipo
/// genérico exige repetir o parâmetro de tipo a cada
/// chamada).
/// </summary>
public static class ResultadoProvedor
{
    public static ResultadoProvedor<T> Ok<T>(T valor) =>
        new(valor, null);

    public static ResultadoProvedor<T> Falha<T>(
        ErroProvedor erro) => new(default, erro);
}

/// <summary>
/// Porta de saída para o provedor Pix (Fase 4, tarefa
/// 4.1). Primeiro provedor: Mercado Pago, API de
/// Orders (decisão 0.5). Um segundo provedor entra
/// atrás desta interface sem redesenhar cobrança,
/// webhook ou conciliação. O dinheiro cai direto na
/// conta do vendedor; a plataforma nunca guarda
/// dinheiro nem dado de cartão.
/// </summary>
public interface IProvedorPix
{
    /// <summary>Nome do provedor, para trilha e tela.</summary>
    string Nome { get; }

    /// <summary>
    /// Cria a cobrança Pix na conta do vendedor.
    /// Repetir com a mesma chave de idempotência não
    /// duplica a cobrança.
    /// </summary>
    Task<ResultadoProvedor<CobrancaProvedor>>
        CriarCobrancaAsync(
            CredencialProvedor credencial,
            NovaCobrancaPix cobranca,
            CancellationToken cancellationToken = default);

    /// <summary>
    /// Consulta a cobrança pelo id do provedor. É daqui
    /// que vêm valor e estado confiáveis — nunca do
    /// corpo do webhook (G4).
    /// </summary>
    Task<ResultadoProvedor<CobrancaProvedor>>
        ConsultarCobrancaAsync(
            CredencialProvedor credencial,
            string idProvedor,
            CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancela a cobrança ainda não paga (título pago,
    /// cancelado ou renegociado não pode deixar QR
    /// pagável circulando — uso na 4.3).
    /// </summary>
    Task<ResultadoProvedor<CobrancaProvedor>>
        CancelarCobrancaAsync(
            CredencialProvedor credencial,
            string idProvedor,
            CancellationToken cancellationToken = default);

    /// <summary>
    /// Testa se a credencial responde na API do
    /// provedor (a tela de credenciais da 4.2 testa a
    /// conexão ao salvar, G3/G7).
    /// </summary>
    Task<ResultadoProvedor<bool>> TestarConexaoAsync(
        CredencialProvedor credencial,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Valida a assinatura do webhook com o segredo do
    /// vendedor/ambiente dono da cobrança, em tempo
    /// constante. O endpoint público é a tarefa 4.4;
    /// a validação mora aqui, atrás da interface.
    /// </summary>
    bool ValidarAssinaturaWebhook(
        string segredoWebhook,
        string idRecurso,
        string? idRequisicao,
        string? cabecalhoAssinatura);
}
