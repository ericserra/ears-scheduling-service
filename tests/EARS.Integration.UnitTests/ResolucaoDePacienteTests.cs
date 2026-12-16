using EARS.Integration.Application.Abstractions;
using EARS.Integration.Application.Dtos;
using EARS.Integration.Application.Options;
using EARS.Integration.Application.UseCases;
using EARS.Integration.Domain.Entities;
using EARS.Integration.Domain.Enums;
using EARS.Integration.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace EARS.Integration.UnitTests;

/// <summary>
/// Identificação do paciente por nome e nascimento. O espelho local sem CPF e
/// sem vínculo não é confiável: o idUnico dele pode apontar para um cadastro
/// criado por engano na Amplimed, e confiar nele repetia o erro a cada consulta.
/// </summary>
public class ResolucaoDePacienteTests
{
    private const string Fone = "5516997598594";
    private const string Nome = "Eric de Souza Serra";
    private static readonly DateOnly Nascimento = new(2000, 6, 29);

    private readonly IConversaRepository _conversas = Substitute.For<IConversaRepository>();
    private readonly IPacienteRepository _pacientes = Substitute.For<IPacienteRepository>();
    private readonly IAmplimedPacientesClient _pacientesClient = Substitute.For<IAmplimedPacientesClient>();
    private readonly IAmplimedAgendamentoClient _agenda = Substitute.For<IAmplimedAgendamentoClient>();
    private readonly ISleekFlowClient _sleekFlow = Substitute.For<ISleekFlowClient>();
    private readonly IRelogio _relogio = Substitute.For<IRelogio>();
    private readonly Conversa _conversa = new(Fone, "c-1", MotivoAtendimento.AgendarConsulta);

    public ResolucaoDePacienteTests()
    {
        _relogio.HojeLocal.Returns(new DateOnly(2026, 12, 16));
        _relogio.AgoraLocal.Returns(new DateTimeOffset(2026, 12, 16, 10, 0, 0, TimeSpan.FromHours(-3)));
        _relogio.AgoraUtc.Returns(new DateTimeOffset(2026, 12, 16, 13, 0, 0, TimeSpan.Zero));

        _sleekFlow.EnviarTextoAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ResultadoEnvio.Ok("m-1"));
        _agenda.ListarProfissionaisAsync(Arg.Any<FiltroProfissionais?>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<ProfissionalAmplimed>());

        _conversa.RegistrarNome(Nome);
        _conversa.RegistrarDataNascimento(Nascimento);
        _conversa.TransicionarPara(EstadoConversa.AguardandoSexoBiologico);
        _conversas.ObterAtivaPorTelefoneAsync(Fone, Arg.Any<CancellationToken>()).Returns(_conversa);
    }

    private static Paciente Espelho(string? cpf = null, bool vinculado = false)
    {
        var paciente = new Paciente(
            Nome, Telefone.Create(Fone), Nascimento, cpf is null ? null : Cpf.Create(cpf));

        if (vinculado) paciente.MarcarCodReferenciaVinculado();
        return paciente;
    }

    private static PacienteAmplimed Remoto(string? codReferencia, string? cpf = null) =>
        new(codReferencia, Nome, cpf, Fone, Nascimento, null, null);

    private async Task Responder()
    {
        var agendamentos = Substitute.For<IAgendamentoRepository>();
        var logs = Substitute.For<IMensagemLogRepository>();
        var uow = Substitute.For<IUnitOfWork>();

        var cancelamento = new CancelarAgendamentoUseCase(
            agendamentos, _agenda, _sleekFlow, logs, Substitute.For<IOutboxRepository>(), uow,
            NullLogger<CancelarAgendamentoUseCase>.Instance);

        var useCase = new ProcessarMensagemRecebidaUseCase(
            _conversas, _pacientes, agendamentos, _pacientesClient, _agenda, _sleekFlow, cancelamento, logs, uow,
            _relogio, Options.Create(new AutomacaoOptions()), Options.Create(new RegrasClinicaOptions()),
            NullLogger<ProcessarMensagemRecebidaUseCase>.Instance);

        await useCase.ExecutarAsync(new MensagemRecebida(Fone, "c-1", "masculino", null, DateTimeOffset.UtcNow));
    }

    private void LocaisSao(params Paciente[] locais) =>
        _pacientes.ListarPorNomeEDataNascimentoAsync(Arg.Any<string>(), Nascimento, Arg.Any<CancellationToken>())
            .Returns(locais);

    private void AmplimedTem(params PacienteAmplimed[] remotos) =>
        _pacientesClient.ListarAsync(Arg.Any<FiltroPacientes>(), Arg.Any<CancellationToken>())
            .Returns(remotos);

    private bool PediuCpf() => _sleekFlow.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(ISleekFlowClient.EnviarTextoAsync))
        .Any(c => ((string)c.GetArguments()[1]!).Contains("Encontrei mais de um cadastro"));

    [Fact]
    public async Task EspelhoComCpfEhConfiavelEnaoConsultaAAmplimed()
    {
        var espelho = Espelho("52998224725");
        LocaisSao(espelho);

        await Responder();

        _conversa.PacienteId.Should().Be(espelho.Id);
        PediuCpf().Should().BeFalse();
        await _pacientesClient.DidNotReceive().ListarAsync(Arg.Any<FiltroPacientes>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EspelhoVinculadoSemCpfTambemEhConfiavel()
    {
        var espelho = Espelho(vinculado: true);
        LocaisSao(espelho);

        await Responder();

        _conversa.PacienteId.Should().Be(espelho.Id);
        PediuCpf().Should().BeFalse();
    }

    [Fact]
    public async Task EspelhoSemCpfComOutroCadastroNaAmplimedPedeOCpf()
    {
        var espelho = Espelho();
        LocaisSao(espelho);
        AmplimedTem(Remoto(espelho.CodReferencia), Remoto("ears-de-outro-cadastro"));

        await Responder();

        _conversa.PacienteId.Should().BeNull();
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoCpf);
        PediuCpf().Should().BeTrue();
    }

    [Fact]
    public async Task EspelhoSemCpfComCadastroSemCodigoNaAmplimedPedeOCpf()
    {
        var espelho = Espelho();
        LocaisSao(espelho);
        AmplimedTem(Remoto(null, "52998224725"));

        await Responder();

        _conversa.Estado.Should().Be(EstadoConversa.AguardandoCpf);
        PediuCpf().Should().BeTrue();
    }

    [Fact]
    public async Task EspelhoSemCpfQueEhOUnicoCadastroDaAmplimedSegueSemPedirCpf()
    {
        var espelho = Espelho();
        LocaisSao(espelho);
        AmplimedTem(Remoto(espelho.CodReferencia));

        await Responder();

        _conversa.PacienteId.Should().Be(espelho.Id);
        PediuCpf().Should().BeFalse();
    }

    [Fact]
    public async Task EspelhoSemCpfSemNenhumCadastroNaAmplimedSegueSemPedirCpf()
    {
        var espelho = Espelho();
        LocaisSao(espelho);
        AmplimedTem();

        await Responder();

        _conversa.PacienteId.Should().Be(espelho.Id);
        PediuCpf().Should().BeFalse();
    }

    [Fact]
    public async Task EspelhoAntigoSemCpfEIgnoradoQuandoHaUmComCpf()
    {
        var antigo = Espelho();
        var comCpf = Espelho("52998224725");
        LocaisSao(antigo, comCpf);

        await Responder();

        _conversa.PacienteId.Should().Be(comCpf.Id);
        PediuCpf().Should().BeFalse();
    }
}
