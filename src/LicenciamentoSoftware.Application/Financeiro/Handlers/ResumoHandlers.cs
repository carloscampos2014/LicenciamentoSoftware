using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Resumo do vendedor (tarefa 1.6): previsão simples de entradas
/// — vencidos, próximos 30 dias e mês seguinte — calculada dos
/// títulos em aberto. Com a flag desligada, módulo inativo sem
/// vazar dado algum (decisão D7). Leitor consulta.
/// </summary>
public sealed class ObterResumoFinanceiroHandler
{
    private readonly IContratoRepository _repo;

    public ObterResumoFinanceiroHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ObterResumoResult> HandleAsync(
        Guid idCliente, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ObterResumoResult.ModuloInativo();

        var resumo = await _repo.ObterResumoAsync(idCliente, ct);
        return new ObterResumoResult.Sucesso(resumo);
    }
}

public abstract record ObterResumoResult
{
    private ObterResumoResult() { }
    public sealed record Sucesso(ResumoFinanceiroResult Resumo)
        : ObterResumoResult;
    public sealed record ModuloInativo : ObterResumoResult;
}
