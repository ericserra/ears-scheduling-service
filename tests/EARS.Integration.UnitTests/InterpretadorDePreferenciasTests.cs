using EARS.Integration.Application.UseCases;
using EARS.Integration.Domain.ValueObjects;
using FluentAssertions;
using Xunit;

namespace EARS.Integration.UnitTests;

/// <summary>
/// As perguntas de preferência da busca de horários: o que vale como resposta,
/// o que manda perguntar de novo e como o filtro é aplicado depois.
/// </summary>
public class InterpretadorDePreferenciasTests
{
    // Quinta-feira, 26/11/2026.
    private static readonly DateOnly Hoje = new(2026, 11, 26);

    [Theory]
    [InlineData("1", "manha")]
    [InlineData("manhã", "manha")]
    [InlineData("De manhã, por favor", "manha")]
    [InlineData("cedo", "manha")]
    [InlineData("2", "tarde")]
    [InlineData("à tarde", "tarde")]
    [InlineData("tarde ou noite", "tarde")]
    [InlineData("3", null)]
    [InlineData("tanto faz", null)]
    [InlineData("qualquer horário", null)]
    [InlineData("manhã ou tarde", null)]
    [InlineData("Não", null)]
    public void TurnoValidoEInterpretado(string resposta, string? esperado)
    {
        InterpretadorDePreferencias.TentarLerTurno(resposta, out var turno).Should().BeTrue();
        turno.Should().Be(esperado);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("talvez")]
    [InlineData("4")]
    public void TurnoIncompreensivelMandaPerguntarDeNovo(string resposta)
    {
        InterpretadorDePreferencias.TentarLerTurno(resposta, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("terça", new[] { 2 })]
    [InlineData("Terça-feira", new[] { 2 })]
    [InlineData("terça ou quinta", new[] { 2, 4 })]
    [InlineData("quinta e terça", new[] { 2, 4 })]
    [InlineData("sábado", new[] { 6 })]
    [InlineData("segunda, quarta e sexta", new[] { 1, 3, 5 })]
    [InlineData("qualquer dia", new int[0])]
    [InlineData("tanto faz", new int[0])]
    public void DiasDaSemanaSaoInterpretados(string resposta, int[] esperado)
    {
        InterpretadorDePreferencias.TentarLerDiasDaSemana(resposta, out var dias).Should().BeTrue();
        dias.Should().Equal(esperado);
    }

    [Theory]
    [InlineData("quero ter uma consulta")]
    [InlineData("talvez")]
    [InlineData("")]
    public void DiaIncompreensivelMandaPerguntarDeNovo(string resposta)
    {
        InterpretadorDePreferencias.TentarLerDiasDaSemana(resposta, out _).Should().BeFalse(
            "'ter' solto numa frase não é terça-feira, e errar o filtro em silêncio é pior do que perguntar");
    }

    [Theory]
    [InlineData("1", "2026-11-26")]
    [InlineData("o quanto antes", "2026-11-26")]
    [InlineData("hoje", "2026-11-26")]
    [InlineData("tanto faz", "2026-11-26")]
    [InlineData("amanhã", "2026-11-27")]
    [InlineData("2", "2026-11-30")]
    [InlineData("a partir da próxima semana", "2026-11-30")]
    [InlineData("10/12", "2026-12-10")]
    [InlineData("10/12/2026", "2026-12-10")]
    [InlineData("10-12-26", "2026-12-10")]
    [InlineData("quero a partir de 5/1", "2027-01-05")]
    public void APartirDeEInterpretado(string resposta, string esperado)
    {
        InterpretadorDePreferencias.TentarLerAPartirDe(resposta, Hoje, out var data).Should().BeTrue();
        data.Should().Be(DateOnly.Parse(esperado));
    }

    [Fact]
    public void ProximaSemanaEmUmaSegundaVaiParaAProximaSegunda()
    {
        var segunda = new DateOnly(2026, 11, 30);

        InterpretadorDePreferencias.TentarLerAPartirDe("2", segunda, out var data).Should().BeTrue();

        data.Should().Be(new DateOnly(2026, 12, 7));
    }

    [Theory]
    [InlineData("25/11/2026")]
    [InlineData("31/02")]
    [InlineData("32/12")]
    [InlineData("13/13")]
    [InlineData("talvez")]
    [InlineData("")]
    public void DataQueJaPassouOuNaoExisteMandaPerguntarDeNovo(string resposta)
    {
        InterpretadorDePreferencias.TentarLerAPartirDe(resposta, Hoje, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("outras datas", true)]
    [InlineData("OUTRAS DATAS", true)]
    [InlineData("ver outras datas", true)]
    [InlineData("mais horários", true)]
    [InlineData("ver mais", true)]
    [InlineData("outros dias", true)]
    [InlineData("1", false)]
    [InlineData("quero o 3", false)]
    [InlineData("", false)]
    public void PedirOutrasDatasEReconhecido(string resposta, bool esperado)
    {
        InterpretadorDePreferencias.PedeOutrasDatas(resposta).Should().Be(esperado);
    }

    [Theory]
    [InlineData("tanto faz", true)]
    [InlineData("Qualquer uma", true)]
    [InlineData("não tenho", true)]
    [InlineData("nenhuma", true)]
    [InlineData("não", true)]
    [InlineData("Dra. Inesângela", false)]
    [InlineData("a Luciane", false)]
    public void SemPreferenciaDeMedica(string resposta, bool esperado)
    {
        InterpretadorDePreferencias.SemPreferencia(resposta).Should().Be(esperado);
    }

    [Fact]
    public void DescricaoDoFiltroSaiEmPortugues()
    {
        var prefs = new PreferenciasDeBusca(
            Turno: PreferenciasDeBusca.Manha,
            DiasSemana: [2, 4],
            APartirDe: new DateOnly(2026, 12, 10));

        InterpretadorDePreferencias.Descrever(prefs, Hoje)
            .Should().Be("de manhã, na terça ou quinta, a partir de 10/12");

        InterpretadorDePreferencias.Descrever(new PreferenciasDeBusca(), Hoje).Should().BeEmpty();
    }

    [Fact]
    public void FiltroRespeitaTurnoEDiaDaSemana()
    {
        var terca9h = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(-3));
        var terca15h = new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.FromHours(-3));
        var quarta9h = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.FromHours(-3));

        var manhaDeTerca = new PreferenciasDeBusca(Turno: PreferenciasDeBusca.Manha, DiasSemana: [2]);

        manhaDeTerca.CasaCom(terca9h).Should().BeTrue();
        manhaDeTerca.CasaCom(terca15h).Should().BeFalse("é terça, mas à tarde");
        manhaDeTerca.CasaCom(quarta9h).Should().BeFalse("é de manhã, mas quarta");

        (manhaDeTerca with { Ampliada = true }).CasaCom(quarta9h).Should().BeTrue(
            "ampliar solta turno e dia da semana");

        new PreferenciasDeBusca().CasaCom(quarta9h).Should().BeTrue("sem preferência nada é filtrado");
    }
}
