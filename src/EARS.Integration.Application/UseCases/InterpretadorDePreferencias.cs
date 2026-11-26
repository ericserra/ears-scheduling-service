using System.Globalization;
using System.Text.RegularExpressions;
using EARS.Integration.Application.Options;
using EARS.Integration.Domain.ValueObjects;

namespace EARS.Integration.Application.UseCases;

/// <summary>
/// Lê as respostas do paciente às perguntas de preferência da busca de horários
/// (médica, turno, dia da semana, data inicial) e descreve o resultado de volta.
/// Funções puras: quando o texto não dá para entender, devolvem falso e o bot
/// pergunta de novo, em vez de gravar um palpite.
/// </summary>
public static partial class InterpretadorDePreferencias
{
    private static readonly string[] NomesDosDias =
        ["domingo", "segunda", "terça", "quarta", "quinta", "sexta", "sábado"];

    /// <summary>"Tanto faz", "qualquer uma", "não tenho": o paciente deixa em aberto.</summary>
    public static bool SemPreferencia(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return false;

        var alvo = RegrasClinicaOptions.Normalizar(texto);

        return alvo.Contains("tanto faz", StringComparison.Ordinal)
               || alvo.Contains("qualquer", StringComparison.Ordinal)
               || alvo.Contains("indiferente", StringComparison.Ordinal)
               || alvo.Contains("nao tenho", StringComparison.Ordinal)
               || alvo.Contains("sem preferencia", StringComparison.Ordinal)
               || alvo.Contains("nenhum", StringComparison.Ordinal)
               || alvo is "nao" or "n";
    }

    /// <summary>
    /// "1", "manhã", "cedo" → manhã; "2", "tarde", "noite" → tarde; "3", "tanto faz",
    /// ou os dois turnos citados → sem filtro (<paramref name="turno"/> nulo).
    /// </summary>
    public static bool TentarLerTurno(string? texto, out string? turno)
    {
        turno = null;
        if (string.IsNullOrWhiteSpace(texto)) return false;

        var alvo = RegrasClinicaOptions.Normalizar(texto);

        var manha = alvo.Contains("manha", StringComparison.Ordinal)
                    || alvo.Contains("cedo", StringComparison.Ordinal);
        var tarde = alvo.Contains("tarde", StringComparison.Ordinal)
                    || alvo.Contains("noite", StringComparison.Ordinal);

        if (manha && tarde) return true;
        if (manha) { turno = PreferenciasDeBusca.Manha; return true; }
        if (tarde) { turno = PreferenciasDeBusca.Tarde; return true; }

        if (alvo == "1") { turno = PreferenciasDeBusca.Manha; return true; }
        if (alvo == "2") { turno = PreferenciasDeBusca.Tarde; return true; }
        if (alvo == "3" || SemPreferencia(alvo)) return true;

        return false;
    }

    /// <summary>
    /// Um ou mais dias da semana ("terça", "terça ou quinta", "seg e qua"), ou
    /// "tanto faz" (lista vazia). Devolve valores de <see cref="DayOfWeek"/>.
    /// </summary>
    public static bool TentarLerDiasDaSemana(string? texto, out IReadOnlyList<int> dias)
    {
        dias = [];
        if (string.IsNullOrWhiteSpace(texto)) return false;

        var achados = new SortedSet<int>();

        foreach (var palavra in PalavrasRegex().Matches(RegrasClinicaOptions.Normalizar(texto)).Select(m => m.Value))
        {
            var dia = DiaDaPalavra(palavra);
            if (dia is { } d) achados.Add(d);
        }

        if (achados.Count > 0)
        {
            dias = achados.ToList();
            return true;
        }

        return SemPreferencia(texto);
    }

    // Só os nomes por extenso: "ter" e "qui" soltos numa frase não são dia da semana,
    // e errar o filtro em silêncio é pior do que perguntar de novo.
    private static int? DiaDaPalavra(string palavra) => palavra switch
    {
        _ when palavra.StartsWith("domingo", StringComparison.Ordinal) => 0,
        _ when palavra.StartsWith("segunda", StringComparison.Ordinal) => 1,
        _ when palavra.StartsWith("terca", StringComparison.Ordinal) => 2,
        _ when palavra.StartsWith("quarta", StringComparison.Ordinal) => 3,
        _ when palavra.StartsWith("quinta", StringComparison.Ordinal) => 4,
        _ when palavra.StartsWith("sexta", StringComparison.Ordinal) => 5,
        _ when palavra.StartsWith("sabado", StringComparison.Ordinal) => 6,
        _ => null,
    };

    /// <summary>
    /// "1" ou "o quanto antes" → hoje; "amanhã"; "2" ou "próxima semana" → a próxima
    /// segunda-feira; ou uma data digitada (10/12, 10/12/2026). Data que já passou
    /// não vale.
    /// </summary>
    public static bool TentarLerAPartirDe(string? texto, DateOnly hoje, out DateOnly data)
    {
        data = hoje;
        if (string.IsNullOrWhiteSpace(texto)) return false;

        var alvo = RegrasClinicaOptions.Normalizar(texto);

        var casou = DataRegex().Match(alvo);
        if (casou.Success)
        {
            var dia = int.Parse(casou.Groups[1].Value, CultureInfo.InvariantCulture);
            var mes = int.Parse(casou.Groups[2].Value, CultureInfo.InvariantCulture);
            var anoTexto = casou.Groups[3].Value;

            var ano = hoje.Year;
            if (anoTexto.Length > 0)
            {
                ano = int.Parse(anoTexto, CultureInfo.InvariantCulture);
                if (ano < 100) ano += 2000;
            }

            if (!TentarMontar(ano, mes, dia, out var lida)) return false;

            // Sem o ano, "05/01" dito em dezembro é janeiro do ano que vem. Dentro do
            // mesmo mês ou depois, uma data passada é erro de digitação, não ano novo.
            if (anoTexto.Length == 0 && lida < hoje && mes < hoje.Month
                && TentarMontar(ano + 1, mes, dia, out var proxima))
                lida = proxima;

            if (lida < hoje) return false;

            data = lida;
            return true;
        }

        if (alvo.Contains("amanha", StringComparison.Ordinal))
        {
            data = hoje.AddDays(1);
            return true;
        }

        if (alvo == "2"
            || alvo.Contains("proxima semana", StringComparison.Ordinal)
            || alvo.Contains("semana que vem", StringComparison.Ordinal))
        {
            var ate = ((int)DayOfWeek.Monday - (int)hoje.DayOfWeek + 7) % 7;
            data = hoje.AddDays(ate == 0 ? 7 : ate);
            return true;
        }

        if (alvo == "1"
            || alvo.Contains("quanto antes", StringComparison.Ordinal)
            || alvo.Contains("hoje", StringComparison.Ordinal)
            || SemPreferencia(alvo))
        {
            data = hoje;
            return true;
        }

        return false;
    }

    private static bool TentarMontar(int ano, int mes, int dia, out DateOnly data)
    {
        data = default;

        if (ano is < 2000 or > 2100 || mes is < 1 or > 12 || dia < 1 || dia > DateTime.DaysInMonth(ano, mes))
            return false;

        data = new DateOnly(ano, mes, dia);
        return true;
    }

    /// <summary>"Outras datas", "mais horários", "ver mais": pede a próxima página da lista.</summary>
    public static bool PedeOutrasDatas(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return false;

        var alvo = RegrasClinicaOptions.Normalizar(texto);

        return alvo.Contains("outras datas", StringComparison.Ordinal)
               || alvo.Contains("outra data", StringComparison.Ordinal)
               || alvo.Contains("outros dias", StringComparison.Ordinal)
               || alvo.Contains("outros horarios", StringComparison.Ordinal)
               || alvo.Contains("mais horarios", StringComparison.Ordinal)
               || alvo.Contains("mais datas", StringComparison.Ordinal)
               || alvo.Contains("ver mais", StringComparison.Ordinal)
               || alvo is "mais" or "outras" or "outros";
    }

    /// <summary>
    /// Resume o filtro em português para o paciente ("de manhã, na terça ou quinta,
    /// a partir de 10/12"). Vazio quando não há filtro.
    /// </summary>
    public static string Descrever(PreferenciasDeBusca prefs, DateOnly hoje)
    {
        var partes = new List<string>();

        if (prefs.Turno == PreferenciasDeBusca.Manha) partes.Add("de manhã");
        else if (prefs.Turno == PreferenciasDeBusca.Tarde) partes.Add("à tarde");

        if (prefs.DiasSemana is { Count: > 0 } dias)
        {
            var nomes = string.Join(" ou ", dias.Select(d => NomesDosDias[d]));
            var preposicao = dias.All(d => d is 0 or 6) ? "no" : dias.All(d => d is not (0 or 6)) ? "na" : "nos dias:";
            partes.Add($"{preposicao} {nomes}");
        }

        if (prefs.APartirDe is { } de && de > hoje)
            partes.Add($"a partir de {de:dd/MM}");

        return string.Join(", ", partes);
    }

    [GeneratedRegex(@"[a-z]+")]
    private static partial Regex PalavrasRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})[/\-.](\d{1,2})(?:[/\-.](\d{2}|\d{4}))?(?!\d)")]
    private static partial Regex DataRegex();
}
