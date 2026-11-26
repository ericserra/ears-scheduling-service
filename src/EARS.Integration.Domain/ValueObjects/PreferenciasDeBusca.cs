namespace EARS.Integration.Domain.ValueObjects;

/// <summary>
/// O que o paciente pediu na busca de horários, em campos que o motor consegue
/// aplicar como filtro. Fica em JSON na conversa, como a lista de horários
/// ofertados, porque só vale enquanto o atendimento durar.
/// </summary>
/// <param name="Profissional">
/// Médica escolhida, como o paciente escreveu. Quando existe, a oferta mostra só
/// a agenda dela — mesmo que sobrem poucas vagas — e a ampliação não a solta.
/// </param>
/// <param name="Turno">"manha", "tarde" ou nulo (tanto faz).</param>
/// <param name="DiasSemana">Valores de <see cref="DayOfWeek"/>; nulo ou vazio é tanto faz.</param>
/// <param name="APartirDe">Primeira data aceita; nulo é "o quanto antes".</param>
/// <param name="Pagina">Página da lista de horários (0 é a primeira), para "outras datas".</param>
/// <param name="Ampliada">Turno e dia da semana deixam de filtrar; médica e data continuam.</param>
/// <param name="Coletadas">As perguntas de preferência já foram todas respondidas.</param>
public sealed record PreferenciasDeBusca(
    string? Profissional = null,
    string? Turno = null,
    IReadOnlyList<int>? DiasSemana = null,
    DateOnly? APartirDe = null,
    int Pagina = 0,
    bool Ampliada = false,
    bool Coletadas = false)
{
    public const string Manha = "manha";
    public const string Tarde = "tarde";

    /// <summary>Se o horário passa nos filtros de turno e dia da semana.</summary>
    public bool CasaCom(DateTimeOffset inicio)
    {
        if (Ampliada) return true;

        if (Turno == Manha && inicio.Hour >= 12) return false;
        if (Turno == Tarde && inicio.Hour < 12) return false;

        if (DiasSemana is { Count: > 0 } dias && !dias.Contains((int)inicio.DayOfWeek)) return false;

        return true;
    }

    /// <summary>Há turno ou dia que possam ser ampliados.</summary>
    public bool TemFiltroAmpliavel => Turno is not null || DiasSemana is { Count: > 0 };
}
