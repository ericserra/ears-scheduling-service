using EARS.Integration.Application.UseCases;
using FluentAssertions;
using Xunit;

namespace EARS.Integration.UnitTests;

/// <summary>Variável de template vazia é recusada pela Meta depois de o SleekFlow aceitar o envio.</summary>
public class NomeParaTemplateTests
{
    [Theory]
    [InlineData("Eric de Souza Serra", "Eric")]
    [InlineData("  Maria  ", "Maria")]
    [InlineData("Marilia Canali Carlos (Inesangela e Danilo)", "Marilia")]
    [InlineData("", "paciente")]
    [InlineData("   ", "paciente")]
    [InlineData(null, "paciente")]
    public void UsaOPrimeiroNomeOuUmTratamentoNeutro(string? nome, string esperado) =>
        NomeParaTemplate.PrimeiroNome(nome).Should().Be(esperado);
}
