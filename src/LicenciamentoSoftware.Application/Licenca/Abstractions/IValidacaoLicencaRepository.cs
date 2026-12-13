using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Licenca.Abstractions;

// UUIDs dos tipos de licença (seed V001)
// Duplicados aqui para evitar acoplamento com a camada de Application de gestão
// Os mesmos valores estão em EmitirLicencaHandler e na migration V001.
public static class TiposLicencaIds
{
    public static readonly Guid Permanente = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid Periodo    = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid Usuarios   = Guid.Parse("33333333-3333-3333-3333-333333333333");
    public static readonly Guid Instalacao = Guid.Parse("44444444-4444-4444-4444-444444444444");
}

/// <summary>
/// Informações enriquecidas de uma licença para o fluxo de validação.
/// Agrega licença + tipo + detalhe em uma única query.
/// </summary>
public sealed record LicencaValidacaoInfo(
    Guid Id,
    Guid IdCliente,
    bool Ativo,
    Guid IdTipoLicenca,
    // Por Período
    DateTime? DataFim,
    bool? RenovacaoAutomatica,
    // Por Usuários
    int? QuantidadeMaximaUsuarios,
    int? MaxSessoesPorUsuario,
    int? TempoLimiteSessaoHoras,
    // Por Instalação
    int? QuantidadeMaximaInstalacoes,
    // Módulo financeiro (Fase 0, tarefa 0.7) — flag por vendedor e
    // suspensão pela régua do contrato ativo da licença. Com a flag
    // desligada, LicencaSuspensaFinanceiro é sempre false e a
    // validação se comporta exatamente como antes do módulo.
    bool ModuloFinanceiroAtivo = false,
    bool LicencaSuspensaFinanceiro = false);

/// <summary>
/// Dados crus da régua do contrato financeiro da licença
/// (spec Fase 2, tarefa 2.3): status e quantidade contratada
/// do contrato, prazos vigentes da configuracao_regua
/// (contrato, depois vendedor, depois global — a mesma
/// resolução da suspensão desde a tarefa 0.7) e os títulos
/// abertos com saldo de principal. É a entrada do cálculo
/// puro de domínio; estágio nenhum vem gravado daqui
/// (decisão E1).
/// </summary>
public sealed record DadosReguaValidacao(
    string StatusContrato,
    int QuantidadeContratada,
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias,
    int DiasAteCancelamento,
    IReadOnlyList<TituloAbertoRegua> TitulosAbertos,
    // Modo de aplicação, adiamento e confirmação ativa
    // (tarefa 2.6, E2/E7): é o aplicado que manda no efeito.
    string ModoAplicacaoEstagios = "automatico",
    bool AdiarEfeitoFimSemana = false,
    int? EstagioConfirmado = null);

/// <summary>
/// Porta de leitura enriquecida para o fluxo de validação de licença.
/// Consolida licença + tipo + detalhe em uma única roundtrip ao banco.
/// </summary>
public interface IValidacaoLicencaRepository
{
    /// <summary>
    /// Busca a licença com todas as informações de detalhe necessárias para validação.
    /// Retorna <c>null</c> se a licença não existir.
    /// </summary>
    Task<LicencaValidacaoInfo?> BuscarParaValidacaoAsync(
        Guid idLicenca,
        CancellationToken ct = default);

    /// <summary>
    /// Busca os dados da régua do contrato financeiro ligado à
    /// licença (tarefa 2.3, decisão E6). Retorna <c>null</c>
    /// quando a licença não tem contrato financeiro ou os
    /// prazos não são legíveis — nesse caso a validação
    /// responde exatamente como antes do módulo, sem os
    /// campos aditivos. Só é chamado com a flag do vendedor
    /// ligada; com a flag desligada, nenhum estágio vaza
    /// (T2.3.3).
    /// </summary>
    Task<DadosReguaValidacao?> BuscarReguaFinanceiraAsync(
        Guid idLicenca,
        CancellationToken ct = default);
}
