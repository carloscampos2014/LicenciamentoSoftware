namespace LicenciamentoSoftware.Application.Licenca.Results;

/// <summary>
/// Resultado discriminado da operação de validação de login.
/// </summary>
public abstract record ValidarLoginResult
{
    private ValidarLoginResult() { }

    /// <summary>
    /// Acesso autorizado.
    /// <para>
    /// <see cref="IdSessao"/> é preenchido apenas para licenças Por Usuários.
    /// Para Permanente e Por Período, a sessão não é gerenciada aqui.
    /// <see cref="Financeiro"/> traz o estágio da régua nos estágios
    /// 0 a 3 (aviso, decisão E6); nulo sem contrato financeiro ou
    /// com a flag do vendedor desligada.
    /// </para>
    /// </summary>
    public sealed record Sucesso(
        Guid? IdSessao,
        StatusFinanceiroValidacao? Financeiro = null) : ValidarLoginResult;

    /// <summary>Input inválido (validação FluentValidation).</summary>
    public sealed record Invalido(IReadOnlyList<string> Erros) : ValidarLoginResult;

    /// <summary>Licença não encontrada para o ID informado.</summary>
    public sealed record LicencaNaoEncontrada : ValidarLoginResult;

    /// <summary>Licença existe mas está inativa (desativada manualmente).</summary>
    public sealed record LicencaInativa : ValidarLoginResult;

    /// <summary>
    /// Licença suspensa pela régua de inadimplência do módulo financeiro
    /// (flag do vendedor ligada e estágio calculado 4 — título do
    /// contrato vencido além do prazo de suspensão). HTTP 422 com a
    /// mensagem-padrão e os campos da decisão E6 (tarefa 2.3).
    /// </summary>
    public sealed record LicencaSuspensa(
        StatusFinanceiroValidacao? Financeiro = null) : ValidarLoginResult;

    /// <summary>
    /// Licença cancelada pela régua de inadimplência (estágio
    /// calculado 5: prazo de cancelamento atingido ou contrato
    /// já cancelado). HTTP 422 com os campos da decisão E6
    /// (tarefa 2.3). O cancelamento confirmado pelo vendedor é
    /// a tarefa 2.6; aqui o efeito acompanha o calculado, como
    /// a suspensão automática desde a tarefa 0.7.
    /// </summary>
    public sealed record LicencaCancelada(
        StatusFinanceiroValidacao? Financeiro = null) : ValidarLoginResult;

    /// <summary>Licença Por Período com data de expiração ultrapassada.</summary>
    public sealed record LicencaExpirada(
        StatusFinanceiroValidacao? Financeiro = null) : ValidarLoginResult;

    /// <summary>
    /// Limite global de usuários simultâneos atingido.
    /// Retorna a quantidade máxima configurada para a licença.
    /// </summary>
    public sealed record LimiteUsuariosAtingido(
        int QuantidadeMaxima,
        StatusFinanceiroValidacao? Financeiro = null) : ValidarLoginResult;

    /// <summary>
    /// Limite de sessões por usuário atingido para o identificador informado.
    /// Retorna o máximo permitido por usuário.
    /// </summary>
    public sealed record LimiteSessionsPorUsuarioAtingido(
        int MaxSessoesPorUsuario,
        StatusFinanceiroValidacao? Financeiro = null) : ValidarLoginResult;

    /// <summary>
    /// Tipo de licença não suporta validação de login (ex: Por Instalação).
    /// O cliente deve usar o endpoint de validação de instalação.
    /// </summary>
    public sealed record TipoLicencaIncompativel(
        string Motivo,
        StatusFinanceiroValidacao? Financeiro = null) : ValidarLoginResult;
}
