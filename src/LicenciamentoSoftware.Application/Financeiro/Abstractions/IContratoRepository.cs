using System.Data;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;

namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Lançada quando o índice único de contrato.licenca_id rejeita a
/// inserção (corrida entre dois cadastros sobre a mesma licença).
/// Decisão D1: um contrato por licença, para sempre.
/// </summary>
public sealed class LicencaJaVinculadaException : Exception
{
    public LicencaJaVinculadaException()
        : base("Licença já possui contrato vinculado.") { }
}

public interface IContratoRepository
{
    /// <summary>Flag do módulo financeiro do vendedor (cliente).</summary>
    Task<bool> ModuloFinanceiroAtivoAsync(Guid idCliente, CancellationToken ct = default);

    /// <summary>Sugestões globais da régua (padrões semeados, decisão 0.1).</summary>
    Task<IReadOnlyList<ReguaSugestaoResult>> ListarReguaGlobalAsync(
        CancellationToken ct = default);

    /// <summary>Padrão global da régua para a periodicidade, se existir.</summary>
    Task<ReguaSugestaoResult?> BuscarReguaGlobalAsync(
        string periodicidade, CancellationToken ct = default);

    /// <summary>
    /// Licença do vendedor com produto/cliente final herdados.
    /// Null quando a licença não existe ou é de outro vendedor
    /// (isolamento por tenant: nem aparece, nem abre).
    /// </summary>
    Task<LicencaDisponivelResult?> BuscarLicencaDoVendedorAsync(
        Guid idCliente, Guid licencaId, CancellationToken ct = default);

    /// <summary>Licenças ativas do vendedor sem nenhum contrato (D1).</summary>
    Task<IReadOnlyList<LicencaDisponivelResult>> ListarLicencasDisponiveisAsync(
        Guid idCliente, CancellationToken ct = default);

    /// <summary>True se a licença já tem contrato, em qualquer status (D1).</summary>
    Task<bool> LicencaJaTemContratoAsync(Guid licencaId, CancellationToken ct = default);

    Task<PagedResult<ContratoResult>> ListarAsync(
        Guid idCliente, string? status, string? clienteFinal,
        string? periodicidade, int pagina, int tamanhoPagina,
        CancellationToken ct = default);

    /// <summary>Detalhe tenant-scoped: contrato de outro vendedor é null.</summary>
    Task<ContratoDetalheResult?> BuscarPorIdAsync(
        Guid idCliente, Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<EventoTrilhaResult>> ListarTrilhaAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default);

    // -----------------------------------------------------------------
    // Escrita: sempre na conexão/transação da unidade de trabalho,
    // para contrato + régua + trilha gravarem na mesma transação.
    // -----------------------------------------------------------------

    /// <exception cref="LicencaJaVinculadaException">
    /// Índice único de licenca_id violado (D1).
    /// </exception>
    Task InserirContratoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Contrato contrato, CancellationToken ct = default);

    Task InserirConfiguracaoReguaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, Guid idCliente, string? periodicidade,
        int diasCarencia, int diasAteRestrito, int diasAteSuspensao,
        int prazoXDias, CancellationToken ct = default);

    Task InserirEventoTrilhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid contratoId, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default);
}
