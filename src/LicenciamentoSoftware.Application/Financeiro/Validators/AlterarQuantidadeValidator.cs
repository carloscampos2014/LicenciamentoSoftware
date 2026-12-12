using FluentValidation;
using LicenciamentoSoftware.Application.Financeiro.Commands;

namespace LicenciamentoSoftware.Application.Financeiro.Validators;

/// <summary>
/// Campos da ampliação/redução (tarefa 1.5): quantidade nova ao
/// menos 1, data nunca futura (retroativa pode — ampliação
/// combinada ontem, registrada hoje; o pro-rata conta da data
/// informada) e motivo limitado, que vai para a trilha. A data é
/// comparada com o dia UTC, como na baixa (decisão D5).
/// </summary>
public sealed class AlterarQuantidadeValidator
    : AbstractValidator<AlterarQuantidadeCommand>
{
    public AlterarQuantidadeValidator()
    {
        RuleFor(x => x.ContratoId).NotEmpty()
            .WithMessage("Contrato é obrigatório.");

        RuleFor(x => x.QuantidadeNova).GreaterThanOrEqualTo(1)
            .WithMessage("Quantidade nova deve ser ao menos 1.");

        RuleFor(x => x.Data)
            .Must(d => d is null || d.Value.Date <= DateTime.UtcNow.Date)
            .WithMessage("Data da alteração não pode ser futura.");

        RuleFor(x => x.Motivo)
            .MaximumLength(500)
            .WithMessage("Motivo deve ter no máximo 500 caracteres.");
    }
}
