using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Correção do e-mail de cobrança e registro de opt-out
/// do cliente final pelo vendedor (Fase 3, tarefa 3.3,
/// decisão F3/LGPD), a partir do contrato: o aviso
/// automático vai para o e-mail corrigido (ou o
/// cadastrado, quando a correção é limpa) e o opt-out
/// suprime o envio automático com registro da supressão
/// — nunca impede o vendedor de cobrar pelos canais
/// dele. Papel OperadorCliente ou acima (D7); flag do
/// módulo desligada ou contrato de outro vendedor é
/// módulo inativo/não encontrado, sem vazar dado. A
/// alteração grava trilha no contrato com o autor.
/// </summary>
public sealed class AtualizarAvisosClienteFinalHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;

    public AtualizarAvisosClienteFinalHandler(
        IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<AtualizarAvisosClienteFinalResult> HandleAsync(
        Guid idCliente, Guid? idUsuario, Guid contratoId,
        string? emailCobranca, bool avisosOptOut,
        CancellationToken ct = default)
    {
        var email = string.IsNullOrWhiteSpace(emailCobranca)
            ? null
            : emailCobranca.Trim();
        if (email is not null && !EmailValido(email))
        {
            return new AtualizarAvisosClienteFinalResult.Invalido(
                ["E-mail de cobrança inválido."]);
        }

        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new AtualizarAvisosClienteFinalResult.ModuloInativo();

        var envio = await _repo.ObterDadosAvisoAsync(
            idCliente, contratoId, ct);
        if (envio?.ClienteFinalId is not { } clienteFinalId)
            return new AtualizarAvisosClienteFinalResult.NaoEncontrado();

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            var atualizou = await _repo.AtualizarAvisosClienteFinalAsync(
                _uow.Connection, _uow.Transaction, idCliente,
                clienteFinalId, email, avisosOptOut, ct);
            if (!atualizou)
            {
                await _uow.RollbackAsync(ct);
                return new AtualizarAvisosClienteFinalResult
                    .NaoEncontrado();
            }

            var dadosDepois = JsonSerializer.Serialize(new
            {
                ClienteFinalId = clienteFinalId,
                EmailCobranca = email,
                AvisosOptOut = avisosOptOut,
            });
            await _repo.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, contratoId,
                "cliente_final_avisos",
                "Avisos de cobrança do cliente final atualizados " +
                $"pelo vendedor: e-mail de cobrança " +
                $"{email ?? "(usa o cadastrado)"}, opt-out " +
                $"{(avisosOptOut ? "registrado" : "removido")}.",
                idUsuario, dadosDepois, ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        return new AtualizarAvisosClienteFinalResult.Sucesso(
            new ClienteFinalAvisosResult(
                clienteFinalId, email, avisosOptOut));
    }

    private static bool EmailValido(string email)
    {
        if (email.Length > 300 || email.Any(char.IsWhiteSpace))
            return false;
        var arroba = email.IndexOf('@', StringComparison.Ordinal);
        return arroba > 0
            && email.IndexOf('@', arroba + 1) < 0
            && email.IndexOf('.', arroba) > arroba + 1
            && !email.EndsWith('.');
    }
}

public abstract record AtualizarAvisosClienteFinalResult
{
    private AtualizarAvisosClienteFinalResult() { }
    public sealed record Sucesso(ClienteFinalAvisosResult Avisos)
        : AtualizarAvisosClienteFinalResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : AtualizarAvisosClienteFinalResult;
    public sealed record NaoEncontrado
        : AtualizarAvisosClienteFinalResult;
    public sealed record ModuloInativo
        : AtualizarAvisosClienteFinalResult;
}
