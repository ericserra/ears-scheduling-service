using System.Text.Json;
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
/// Perguntas de preferência e oferta de horários: filtro por médica, turno e dia,
/// página de 10, "outras datas" e a ampliação quando não há horário na preferência.
/// Quinta-feira, 26/11/2026, 10h (horário local, -03:00).
/// </summary>
public class BuscaDeHorariosTests
{
    private const string Fone = "5551988887777";
    private static readonly TimeSpan Local = TimeSpan.FromHours(-3);

    private readonly IConversaRepository _conversas = Substitute.For<IConversaRepository>();
    private readonly IAmplimedAgendamentoClient _amplimed = Substitute.For<IAmplimedAgendamentoClient>();
    private readonly ISleekFlowClient _sleekFlow = Substitute.For<ISleekFlowClient>();
    private readonly IRelogio _relogio = Substitute.For<IRelogio>();
    private readonly Conversa _conversa = new(Fone, "c-1", MotivoAtendimento.AgendarConsulta);

    public BuscaDeHorariosTests()
    {
        _relogio.HojeLocal.Returns(new DateOnly(2026, 11, 26));
        _relogio.AgoraLocal.Returns(new DateTimeOffset(2026, 11, 26, 10, 0, 0, Local));
        _relogio.AgoraUtc.Returns(new DateTimeOffset(2026, 11, 26, 13, 0, 0, TimeSpan.Zero));

        _sleekFlow.EnviarTextoAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ResultadoEnvio.Ok("m-1"));
        _conversas.ObterAtivaPorTelefoneAsync(Fone, Arg.Any<CancellationToken>()).Returns(_conversa);
    }

    private ProcessarMensagemRecebidaUseCase Criar()
    {
        var agendamentos = Substitute.For<IAgendamentoRepository>();
        var logs = Substitute.For<IMensagemLogRepository>();
        var uow = Substitute.For<IUnitOfWork>();

        var cancelamento = new CancelarAgendamentoUseCase(
            agendamentos, _amplimed, _sleekFlow, logs, Substitute.For<IOutboxRepository>(), uow,
            NullLogger<CancelarAgendamentoUseCase>.Instance);

        return new ProcessarMensagemRecebidaUseCase(
            _conversas, Substitute.For<IPacienteRepository>(), agendamentos,
            Substitute.For<IAmplimedPacientesClient>(), _amplimed, _sleekFlow, cancelamento, logs, uow,
            _relogio, Options.Create(new AutomacaoOptions()), Options.Create(new RegrasClinicaOptions()),
            NullLogger<ProcessarMensagemRecebidaUseCase>.Instance);
    }

    private static MensagemRecebida Texto(string texto) => new(Fone, "c-1", texto, null, DateTimeOffset.UtcNow);

    private async Task Responder(string texto) => await Criar().ExecutarAsync(Texto(texto));

    private List<string> Enviados() => _sleekFlow.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(ISleekFlowClient.EnviarTextoAsync))
        .Select(c => (string)c.GetArguments()[1]!)
        .ToList();

    private string Ultima() => Enviados().Last();

    private static ProfissionalAmplimed Medica(string codigo, string nome) =>
        new(codigo, nome, null, false, null, [], [], []);

    private static HorarioDisponivel Slot(string id, string codigo, int dia, int hora) =>
        new(id, codigo, new DateTimeOffset(2026, 12, dia, hora, 0, 0, Local), false, null, null, null, null, null);

    private void Agenda(params (ProfissionalAmplimed Medica, HorarioDisponivel[] Horarios)[] medicas)
    {
        _amplimed.ListarProfissionaisAsync(Arg.Any<FiltroProfissionais?>(), Arg.Any<CancellationToken>())
            .Returns(medicas.Select(m => m.Medica).ToList());

        foreach (var (medica, horarios) in medicas)
        {
            _amplimed.ListarHorariosDisponiveisAsync(
                    medica.CodigoProfissional, Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
                .Returns(horarios);
        }
    }

    private void EstadoInicial(EstadoConversa estado, PreferenciasDeBusca? preferencias = null)
    {
        if (preferencias is not null)
            _conversa.RegistrarPreferenciasBusca(JsonSerializer.Serialize(preferencias));

        _conversa.TransicionarPara(estado);
    }

    private PreferenciasDeBusca Preferencias() =>
        JsonSerializer.Deserialize<PreferenciasDeBusca>(_conversa.PreferenciasBuscaJson!)!;

    // -----------------------------------------------------------------------
    // As quatro perguntas
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ConvenioAbreAsPerguntasDePreferenciaNaOrdemDaClinica()
    {
        EstadoInicial(EstadoConversa.AguardandoConvenio);

        await Responder("particular");
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoProfissional);
        Ultima().Should().Contain("preferência por alguma médica");

        await Responder("tanto faz");
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoTurno);
        Ultima().Should().Contain("1. Manhã").And.Contain("2. Tarde").And.Contain("3. Tanto faz");

        await Responder("2");
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoDiaSemana);

        await Responder("terça ou quinta");
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoAPartirDe);
        Ultima().Should().Contain("quanto antes").And.Contain("próxima semana");

        await Responder("10/12");
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoNomePaciente);

        var prefs = Preferencias();
        prefs.Profissional.Should().BeNull();
        prefs.Turno.Should().Be(PreferenciasDeBusca.Tarde);
        prefs.DiasSemana.Should().Equal(2, 4);
        prefs.APartirDe.Should().Be(new DateOnly(2026, 12, 10));
        prefs.Coletadas.Should().BeTrue();
    }

    [Fact]
    public async Task RespostaIncompreensivelRepeteAPerguntaSemAvancar()
    {
        EstadoInicial(EstadoConversa.AguardandoTurno, new PreferenciasDeBusca());

        await Responder("talvez");

        _conversa.Estado.Should().Be(EstadoConversa.AguardandoTurno);
        Ultima().Should().Contain("Não entendi");
    }

    [Fact]
    public async Task DataQueJaPassouNaoEAceita()
    {
        EstadoInicial(EstadoConversa.AguardandoAPartirDe, new PreferenciasDeBusca());

        await Responder("01/11");

        _conversa.Estado.Should().Be(EstadoConversa.AguardandoAPartirDe);
        Ultima().Should().Contain("Não entendi a data");
    }

    [Fact]
    public async Task OQuantoAntesNaoGravaDataInicial()
    {
        EstadoInicial(EstadoConversa.AguardandoAPartirDe, new PreferenciasDeBusca());

        await Responder("o quanto antes");

        Preferencias().APartirDe.Should().BeNull("hoje é o padrão da busca");
    }

    // -----------------------------------------------------------------------
    // Médica escolhida
    // -----------------------------------------------------------------------

    [Fact]
    public async Task MedicaEscolhidaMostraSoAAgendaDelaMesmoComPoucasVagas()
    {
        var ines = Medica("A", "Dra. Inesângela");
        var luciane = Medica("B", "Luciane Pauletti");

        Agenda(
            (ines, [Slot("a1", "A", 10, 9), Slot("a2", "A", 11, 9)]),
            (luciane, [Slot("b1", "B", 2, 9), Slot("b2", "B", 3, 9), Slot("b3", "B", 4, 9)]));

        EstadoInicial(EstadoConversa.AguardandoProfissional, new PreferenciasDeBusca(Coletadas: true));

        await Responder("Inesangela");

        var oferta = Ultima();
        oferta.Should().Contain("Inesângela");
        oferta.Should().NotContain("Luciane", "quem escolheu a médica quer a agenda dela, mesmo que outra tenha vaga antes");
        oferta.Should().Contain("1.").And.Contain("2.").And.NotContain("3.");
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoEscolhaHorario);

        await _amplimed.DidNotReceive().ListarHorariosDisponiveisAsync(
            "B", Arg.Any<DateOnly>(), Arg.Any<DateOnly>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MedicaSemAgendaPedeOutraEmVezDeTransferir()
    {
        Agenda((Medica("B", "Luciane Pauletti"), [Slot("b1", "B", 2, 9)]));
        EstadoInicial(EstadoConversa.AguardandoProfissional, new PreferenciasDeBusca(Coletadas: true));

        await Responder("Inesangela");

        _conversa.Estado.Should().Be(EstadoConversa.AguardandoProfissional);
        Ultima().Should().Contain("outra médica").And.Contain("tanto faz");
        Preferencias().Profissional.Should().BeNull();

        await _sleekFlow.DidNotReceive().TransferirParaAtendimentoAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MedicaSemNenhumHorarioNoPeriodoVaiParaARecepcaoSemOferecerOutra()
    {
        Agenda((Medica("A", "Dra. Inesângela"), []));
        EstadoInicial(EstadoConversa.AguardandoProfissional, new PreferenciasDeBusca(Coletadas: true));

        await Responder("Inesangela");

        Enviados().Should().Contain(t => t.Contains("não tem horário livre"));
        _conversa.Estado.Should().Be(EstadoConversa.TransferidaParaHumano);
    }

    // -----------------------------------------------------------------------
    // Filtro, página e "outras datas"
    // -----------------------------------------------------------------------

    [Fact]
    public async Task TurnoEDiaFiltramAOferta()
    {
        // 1/12 é terça, 2/12 quarta.
        Agenda((Medica("A", "Dra. Inesângela"),
        [
            Slot("terca-manha", "A", 1, 9), Slot("terca-tarde", "A", 1, 15),
            Slot("quarta-manha", "A", 2, 9), Slot("quarta-tarde", "A", 2, 15),
        ]));

        EstadoInicial(
            EstadoConversa.AguardandoProfissional,
            new PreferenciasDeBusca(Turno: PreferenciasDeBusca.Tarde, DiasSemana: [3], Coletadas: true));

        await Responder("tanto faz");

        var oferta = JsonSerializer.Deserialize<List<OpcaoHorario>>(_conversa.HorariosOfertadosJson!)!;
        oferta.Select(o => o.IdHorario).Should().Equal("quarta-tarde");
        Ultima().Should().Contain("à tarde").And.Contain("na quarta");
    }

    [Fact]
    public async Task ListaTemDezHorariosPorPaginaEOutrasDatasMostraAProxima()
    {
        var dia = Medica("A", "Dra. Inesângela");
        var slots = Enumerable.Range(0, 12)
            .Select(i => Slot($"s{i}", "A", 1 + i, 9))
            .ToArray();

        Agenda((dia, slots));
        EstadoInicial(EstadoConversa.AguardandoProfissional, new PreferenciasDeBusca(Coletadas: true));

        await Responder("tanto faz");

        var primeira = Ultima();
        primeira.Should().Contain("10.").And.NotContain("11.");
        primeira.Should().Contain("OUTRAS DATAS");
        primeira.Should().Contain("ter 01/12", "o dia da semana ajuda a escolher");

        await Responder("outras datas");

        var segunda = Ultima();
        segunda.Should().StartWith("Mais horários livres:");
        segunda.Should().Contain("1.").And.Contain("2.").And.NotContain("3.");
        segunda.Should().NotContain("OUTRAS DATAS", "não há mais páginas");
        Preferencias().Pagina.Should().Be(1);

        // A escolha agora vale para a página nova: o 1 é o 11º horário.
        var oferta = JsonSerializer.Deserialize<List<OpcaoHorario>>(_conversa.HorariosOfertadosJson!)!;
        oferta.Select(o => o.IdHorario).Should().Equal("s10", "s11");
    }

    [Fact]
    public async Task OutrasDatasSemMaisHorariosMantemAListaAnterior()
    {
        Agenda((Medica("A", "Dra. Inesângela"), [Slot("s0", "A", 1, 9), Slot("s1", "A", 2, 9)]));
        EstadoInicial(EstadoConversa.AguardandoProfissional, new PreferenciasDeBusca(Coletadas: true));

        await Responder("tanto faz");
        var oferta = _conversa.HorariosOfertadosJson;

        await Responder("outras datas");

        Ultima().Should().Contain("todos os horários que encontrei");
        _conversa.HorariosOfertadosJson.Should().Be(oferta);
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoEscolhaHorario);
        Preferencias().Pagina.Should().Be(0);
    }

    // -----------------------------------------------------------------------
    // Ampliar a busca
    // -----------------------------------------------------------------------

    [Fact]
    public async Task SemHorarioNaPreferenciaOferecaAmpliarEMantemAMedica()
    {
        // Só há horário de manhã; o paciente quer à tarde.
        Agenda((Medica("A", "Dra. Inesângela"), [Slot("a1", "A", 1, 9), Slot("a2", "A", 2, 9)]));

        EstadoInicial(
            EstadoConversa.AguardandoProfissional,
            new PreferenciasDeBusca(Turno: PreferenciasDeBusca.Tarde, Coletadas: true));

        await Responder("Inesangela");

        _conversa.Estado.Should().Be(EstadoConversa.AguardandoAmpliarBusca);
        Ultima().Should().Contain("ampliar").And.Contain("à tarde").And.Contain("mantendo a médica");

        await _sleekFlow.DidNotReceive().TransferirParaAtendimentoAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AceitarAmpliarSoltaTurnoEDiaMasNaoAMedica()
    {
        Agenda(
            (Medica("A", "Dra. Inesângela"), [Slot("a1", "A", 1, 9)]),
            (Medica("B", "Luciane Pauletti"), [Slot("b1", "B", 1, 15)]));

        EstadoInicial(
            EstadoConversa.AguardandoAmpliarBusca,
            new PreferenciasDeBusca(
                Profissional: "Inesangela", Turno: PreferenciasDeBusca.Tarde, Coletadas: true));

        await Responder("sim");

        var oferta = Ultima();
        oferta.Should().Contain("Inesângela").And.NotContain("Luciane");
        Preferencias().Ampliada.Should().BeTrue();
        _conversa.Estado.Should().Be(EstadoConversa.AguardandoEscolhaHorario);
    }

    [Fact]
    public async Task RecusarAmpliarTransfereParaARecepcao()
    {
        EstadoInicial(
            EstadoConversa.AguardandoAmpliarBusca,
            new PreferenciasDeBusca(Turno: PreferenciasDeBusca.Tarde, Coletadas: true));

        await Responder("não");

        _conversa.Estado.Should().Be(EstadoConversa.TransferidaParaHumano);
        await _sleekFlow.Received(1).TransferirParaAtendimentoAsync(
            Fone, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RespostaIncompreensivelAoAmpliarRepeteAPergunta()
    {
        EstadoInicial(
            EstadoConversa.AguardandoAmpliarBusca,
            new PreferenciasDeBusca(Turno: PreferenciasDeBusca.Tarde, Coletadas: true));

        await Responder("hmm");

        _conversa.Estado.Should().Be(EstadoConversa.AguardandoAmpliarBusca);
        Ultima().Should().Contain("SIM ou NÃO");
    }

    [Fact]
    public async Task DataInicialAfastaHorariosAnteriores()
    {
        Agenda((Medica("A", "Dra. Inesângela"), [Slot("cedo", "A", 1, 9), Slot("tarde", "A", 15, 9)]));

        EstadoInicial(
            EstadoConversa.AguardandoProfissional,
            new PreferenciasDeBusca(APartirDe: new DateOnly(2026, 12, 10), Coletadas: true));

        await Responder("tanto faz");

        var oferta = JsonSerializer.Deserialize<List<OpcaoHorario>>(_conversa.HorariosOfertadosJson!)!;
        oferta.Select(o => o.IdHorario).Should().Equal("tarde");
        Ultima().Should().Contain("a partir de 10/12");
    }
}
