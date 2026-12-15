using EARS.Integration.Application.Dtos;
using FluentAssertions;
using Xunit;

namespace EARS.Integration.UnitTests;

public class EscolhaDeContatoTests
{
    private const string Com9 = "5551993635079";
    private const string Sem9 = "555193635079";

    private static readonly DateTimeOffset Antes = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Depois = Antes.AddDays(3);

    private static ContatoEncontrado Contato(string telefone, DateTimeOffset? paciente = null, DateTimeOffset? clinica = null) =>
        new(Guid.NewGuid().ToString(), telefone, paciente, clinica);

    private static ConsultaDeContatos Consulta(params ContatoEncontrado[] contatos) =>
        new(Com9, false, null, contatos);

    [Fact]
    public void SemContatoNenhumMantemOTelefoneDoCadastro() =>
        EscolhaDeContato.Escolher(Com9, Consulta()).Should().Be(Com9);

    [Fact]
    public void SoExisteSemONonoUsaSemONono() =>
        EscolhaDeContato.Escolher(Com9, Consulta(Contato(Sem9))).Should().Be(Sem9);

    [Fact]
    public void SoExisteComONonoUsaComONono() =>
        EscolhaDeContato.Escolher(Sem9, Consulta(Contato(Com9))).Should().Be(Com9);

    [Fact]
    public void ExistindoOsDoisVaiParaOQueOPacienteUsouPorUltimo() =>
        EscolhaDeContato.Escolher(Com9, Consulta(Contato(Com9, Antes), Contato(Sem9, Depois))).Should().Be(Sem9);

    [Fact]
    public void ExistindoOsDoisSemMensagemDoPacienteVaiParaOQueAClinicaUsouPorUltimo() =>
        EscolhaDeContato.Escolher(Com9, Consulta(Contato(Com9, null, Antes), Contato(Sem9, null, Depois))).Should().Be(Sem9);

    [Fact]
    public void ExistindoOsDoisEmpatadosFicaNoTelefoneOriginal() =>
        EscolhaDeContato.Escolher(Com9, Consulta(Contato(Sem9), Contato(Com9))).Should().Be(Com9);

    [Fact]
    public void FalhaNaConsultaMantemOTelefoneDoCadastro() =>
        EscolhaDeContato.Escolher(Com9, new ConsultaDeContatos(Com9, true, "500: erro", [Contato(Sem9)]))
            .Should().Be(Com9);
}
