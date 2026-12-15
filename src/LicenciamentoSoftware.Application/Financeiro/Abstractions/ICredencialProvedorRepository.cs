using System.Data;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Abstractions;

/// <summary>
/// Texto do ambiente da credencial como ele viaja na
/// API, na tela e no banco (decisão G7): "teste" ou
/// "producao", sem acento — o rótulo bonito é da tela.
/// </summary>
public static class AmbienteProvedorTexto
{
    public static string ParaTexto(AmbienteProvedor ambiente) =>
        ambiente == AmbienteProvedor.Producao
            ? "producao"
            : "teste";

    public static bool TentarParse(
        string? texto, out AmbienteProvedor ambiente)
    {
        ambiente = AmbienteProvedor.Teste;
        if (string.Equals(
                texto, "teste", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(
                texto, "producao",
                StringComparison.OrdinalIgnoreCase))
        {
            ambiente = AmbienteProvedor.Producao;
            return true;
        }
        return false;
    }
}

/// <summary>
/// Linha da credencial como está no banco: token e
/// segredo ainda protegidos. Só quem vai chamar o
/// provedor descriptografa, em memória, no momento da
/// chamada (decisão G3) — esta linha nunca vira
/// resposta de API, log ou trilha.
/// </summary>
public sealed record LinhaCredencialProtegida(
    AmbienteProvedor Ambiente,
    string AccessTokenProtegido,
    string SegredoWebhookProtegido,
    DateTime? ConexaoTestadaEm,
    DateTime CriadoEm,
    DateTime AtualizadoEm);

/// <summary>
/// Credenciais do provedor Pix do vendedor (Fase 4,
/// tarefa 4.2, decisões G3/G7): uma por ambiente,
/// criptografadas em repouso, separadas por conta —
/// credencial de um vendedor nunca é lida nem usada
/// em cobrança de outro. Leituras abrem conexão
/// própria; escritas participam da unidade de
/// trabalho para credencial + trilha gravarem juntas.
/// </summary>
public interface ICredencialProvedorRepository
{
    /// <summary>Nome do provedor gravado na linha.</summary>
    string Provedor { get; }

    /// <summary>
    /// Estado para a tela: ambiente ativo, o que está
    /// configurado em cada ambiente e quando — sem
    /// nenhum valor de credencial.
    /// </summary>
    Task<ProvedorPixStatusResult> ObterStatusAsync(
        Guid idCliente, CancellationToken ct = default);

    /// <summary>
    /// Linha protegida de um ambiente do vendedor, ou
    /// nulo quando não há credencial cadastrada nele.
    /// </summary>
    Task<LinhaCredencialProtegida?> BuscarAsync(
        Guid idCliente, AmbienteProvedor ambiente,
        CancellationToken ct = default);

    /// <summary>
    /// Cadastra ou substitui a credencial do ambiente
    /// (colar outra por cima; a antiga deixa de valer).
    /// Devolve true quando já existia uma — a trilha
    /// distingue cadastrada de substituída.
    /// <paramref name="conexaoTestada"/> marca o teste
    /// de conexão feito ao salvar: substituir zera o
    /// teste anterior até o novo passar (G7).
    /// </summary>
    Task<bool> SalvarAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, AmbienteProvedor ambiente,
        string accessTokenProtegido,
        string segredoWebhookProtegido,
        bool conexaoTestada, Guid? atorUsuarioId,
        CancellationToken ct = default);

    /// <summary>
    /// Remove a credencial do ambiente. False quando
    /// não havia nada cadastrado nele.
    /// </summary>
    Task<bool> RemoverAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, AmbienteProvedor ambiente,
        CancellationToken ct = default);

    /// <summary>
    /// Marca o último teste de conexão com sucesso —
    /// é o que libera ativar produção (G7).
    /// </summary>
    Task MarcarConexaoTestadaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, AmbienteProvedor ambiente,
        CancellationToken ct = default);

    /// <summary>
    /// Troca o ambiente ativo do vendedor (um só, G7).
    /// A trava de produção testada é do handler.
    /// </summary>
    Task TrocarAmbienteAtivoAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, AmbienteProvedor ambiente,
        CancellationToken ct = default);

    /// <summary>
    /// Evento de trilha do vendedor (sem contrato nem
    /// título): credencial cadastrada/substituída/
    /// removida/testada e ambiente trocado, sempre sem
    /// o valor da credencial (spec 4.7).
    /// </summary>
    Task InserirEventoTrilhaAsync(
        IDbConnection connection, IDbTransaction transaction,
        Guid idCliente, string tipoEvento, string descricao,
        Guid? atorUsuarioId, string? dadosDepoisJson,
        CancellationToken ct = default);
}
