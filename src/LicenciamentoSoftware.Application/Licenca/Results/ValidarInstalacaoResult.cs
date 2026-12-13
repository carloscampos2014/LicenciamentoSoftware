namespace LicenciamentoSoftware.Application.Licenca.Results;

/// <summary>
/// Resultado discriminado da operação de validação de instalação.
/// </summary>
public abstract record ValidarInstalacaoResult
{
    private ValidarInstalacaoResult() { }

    /// <summary>
    /// Instalação autorizada.
    /// <para>
    /// <see cref="JaRegistrada"/> indica se a máquina já estava registrada (idempotência).
    /// <see cref="Financeiro"/> traz o estágio da régua nos estágios
    /// 0 a 3 (aviso, decisão E6); nulo sem contrato financeiro ou
    /// com a flag do vendedor desligada.
    /// </para>
    /// </summary>
    public sealed record Sucesso(
        Guid IdInstalacao,
        bool JaRegistrada,
        StatusFinanceiroValidacao? Financeiro = null) : ValidarInstalacaoResult;

    /// <summary>Input inválido (validação FluentValidation).</summary>
    public sealed record Invalido(IReadOnlyList<string> Erros) : ValidarInstalacaoResult;

    /// <summary>Licença não encontrada para o ID informado.</summary>
    public sealed record LicencaNaoEncontrada : ValidarInstalacaoResult;

    /// <summary>Licença existe mas está inativa (desativada manualmente).</summary>
    public sealed record LicencaInativa : ValidarInstalacaoResult;

    /// <summary>
    /// Licença suspensa pela régua de inadimplência do módulo financeiro
    /// (flag do vendedor ligada e estágio calculado 4). HTTP 422 com a
    /// mensagem-padrão e os campos da decisão E6 (tarefa 2.3).
    /// </summary>
    public sealed record LicencaSuspensa(
        StatusFinanceiroValidacao? Financeiro = null) : ValidarInstalacaoResult;

    /// <summary>
    /// Licença cancelada pela régua de inadimplência (estágio
    /// calculado 5). HTTP 422 com os campos da decisão E6
    /// (tarefa 2.3).
    /// </summary>
    public sealed record LicencaCancelada(
        StatusFinanceiroValidacao? Financeiro = null) : ValidarInstalacaoResult;

    /// <summary>Licença Por Período com data de expiração ultrapassada.</summary>
    public sealed record LicencaExpirada(
        StatusFinanceiroValidacao? Financeiro = null) : ValidarInstalacaoResult;

    /// <summary>
    /// Instalação nova recusada pela régua de inadimplência
    /// (tarefa 2.4): do estágio 2 (tolerância) em diante, a
    /// plataforma não registra máquina adicional enquanto o
    /// título que manda estiver vencido. Quem já está
    /// registrado segue validando nos estágios 2 e 3; troca de
    /// máquina (liberar a antiga e registrar a nova, decisão
    /// 0.3/B1) não conta como instalação nova e é permitida.
    /// HTTP 422 com motivo financeiro explícito e os campos
    /// da decisão E6 — distinto do limite de instalações
    /// atingido (429).
    /// </summary>
    public sealed record InstalacaoNovaRecusadaFinanceiro(
        StatusFinanceiroValidacao Financeiro) : ValidarInstalacaoResult;

    /// <summary>
    /// Limite de instalações registradas atingido para esta licença.
    /// Retorna a quantidade máxima configurada.
    /// </summary>
    public sealed record LimiteInstalacoesAtingido(
        int QuantidadeMaxima,
        StatusFinanceiroValidacao? Financeiro = null) : ValidarInstalacaoResult;

    /// <summary>
    /// Tipo de licença não é Por Instalação.
    /// O cliente deve usar o endpoint de validação de login.
    /// </summary>
    public sealed record TipoLicencaIncompativel(
        string Motivo,
        StatusFinanceiroValidacao? Financeiro = null) : ValidarInstalacaoResult;
}
