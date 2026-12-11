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
/// Duas consultas confirmadas para o mesmo número: o botão do template não diz de
/// qual consulta é, então o serviço pergunta em vez de agir sempre sobre a última
/// confirmação enviada.
/// </summary>
public class ConsultasSimultaneasTests
{
    private const string Fone = "5551988887777";

    private readonly IAgendamentoRepository _agendamentos = Substitute.For<IAgendamentoRepository>();
    private readonly IConversaRepository _conversas = Substitute.For<IConversaRepository>();
    private readonly IRelogio _relogio = Substitute.For<IRelogio>();
    private readonly IAmplimedAgendamentoClient _amplimed = Substitute.For<IAmplimedAgendamentoClient>();
    private readonly ISleekFlowClient _sleekFlow = Substitute.For<ISleekFlowClient>();
    private readonly IMensagemLogRepository _logs = Substitute.For<IMensagemLogRepository>();
    private readonly IOutboxRepository _outbox = Substitute.For<IOutboxRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly DateTimeOffset _t0 = new(2026, 11, 19, 15, 0, 0, TimeSpan.Zero);
    private readonly Agendamento _primeira;
    private readonly Agendamento _segunda;

    public ConsultasSimultaneasTests()
    {
        _relogio.AgoraUtc.Returns(_t0);
        _relogio.ParaLocal(Arg.Any<DateTimeOffset>()).Returns(c => c.Arg<DateTimeOffset>().ToOffset(TimeSpan.FromHours(-3)));
        _amplimed.AlterarStatusAsync(
                Arg.Any<string>(), Arg.Any<long>(), Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _sleekFlow.EnviarBotoesAsync(Arg.Any<EnvioBotoesRequest>(), Arg.Any<CancellationToken>())
            .Returns(ResultadoEnvio.Ok("m-1"));

        var paciente = new Paciente("Maria Souza", Telefone.Create(Fone));
        _primeira = NovaConsulta(paciente, 1, new DateTimeOffset(2026, 11, 20, 12, 30, 0, TimeSpan.Zero));
        _segunda = NovaConsulta(paciente, 2, new DateTimeOffset(2026, 11, 20, 13, 10, 0, TimeSpan.Zero));

        _agendamentos.ListarAguardandoRespostaPorTelefoneAsync(Fone, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new[] { _primeira, _segunda });
        _agendamentos.ObterAtivoMaisRecentePorTelefoneAsync(Fone, Arg.Any<CancellationToken>()).Returns(_segunda);
    }

    private static Agendamento NovaConsulta(Paciente paciente, long idAmplimed, DateTimeOffset inicio)
    {
        var consulta = Agendamento.DaAgenda(
            "57622", idAmplimed, paciente.Id, "Dra. Inesângela", inicio, 30, StatusAgendamento.Agendado);
        typeof(Agendamento).GetProperty(nameof(Agendamento.Paciente))!.SetValue(consulta, paciente);
        consulta.MarcarConfirmacaoEnviada();
        consulta.MarcarEtiquetaConfirmacaoAplicada();
        return consulta;
    }

    private ProcessarRespostaConfirmacaoUseCase Criar()
    {
        var cancelamento = new CancelarAgendamentoUseCase(
            _agendamentos, _amplimed, _sleekFlow, _logs, _outbox, _uow,
            NullLogger<CancelarAgendamentoUseCase>.Instance);

        return new ProcessarRespostaConfirmacaoUseCase(
            _agendamentos, _conversas, _relogio, _amplimed, _sleekFlow, _logs, _outbox,
            cancelamento, Options.Create(new RegrasClinicaOptions()), _uow,
            NullLogger<ProcessarRespostaConfirmacaoUseCase>.Instance);
    }

    private static MensagemRecebida Botao(string payload) => new(Fone, "c-1", null, payload, DateTimeOffset.UtcNow);

    private static MensagemRecebida Texto(string texto) => new(Fone, "c-1", texto, null, DateTimeOffset.UtcNow);

    private static string Escolha(string acao, Agendamento consulta) =>
        $"{ProcessarRespostaConfirmacaoUseCase.PrefixoEscolha}{acao}:{consulta.Id:N}";

    private static string EscolhaTodas(string acao) =>
        $"{ProcessarRespostaConfirmacaoUseCase.PrefixoEscolha}{acao}:todas";

    [Theory]
    [InlineData("confirmar")]
    [InlineData("cancelar")]
    [InlineData("remarcar")]
    public async Task BotaoDoTemplateComDuasConsultasPerguntaQualEDeixaAmbasIntactas(string payload)
    {
        var tratada = await Criar().ExecutarAsync(Botao(payload));

        tratada.Should().BeTrue();
        await _sleekFlow.Received(1).EnviarBotoesAsync(
            Arg.Is<EnvioBotoesRequest>(r =>
                r.Telefone == Fone
                && r.Texto.Contains("2 consultas")
                && r.Botoes.Select(b => b.Id).SequenceEqual(new[]
                {
                    Escolha(payload, _primeira), Escolha(payload, _segunda), EscolhaTodas(payload)
                })
                && r.Botoes.Select(b => b.Titulo).SequenceEqual(new[] { "20/11 09:30", "20/11 10:10", "Todas" })),
            Arg.Any<CancellationToken>());

        // Perguntar qual consulta não é uma ação a executar: só guarda a espera da escolha.
        _primeira.AcaoPendenteVigente(_t0, TimeSpan.FromHours(6)).Should().BeNull();
        _segunda.AcaoPendenteVigente(_t0, TimeSpan.FromHours(6)).Should().BeNull();
        _primeira.EscolhaPendenteVigente(_t0, TimeSpan.FromHours(6)).Should().Be(payload);
        _segunda.EscolhaPendenteVigente(_t0, TimeSpan.FromHours(6)).Should().Be(payload);
        _primeira.Status.Should().Be(StatusAgendamento.Agendado);
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
        await _amplimed.DidNotReceive().AlterarStatusAsync(
            Arg.Any<string>(), Arg.Any<long>(), Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task EscolherAPrimeiraConsultaPerguntaSobreAPrimeira()
    {
        await Criar().ExecutarAsync(Botao(Escolha("confirmar", _primeira)));

        _primeira.AcaoPendenteConfirmacao.Should().Be("confirmar");
        _segunda.AcaoPendenteConfirmacao.Should().BeNull();
        await _sleekFlow.Received(1).EnviarBotoesAsync(
            Arg.Is<EnvioBotoesRequest>(r =>
                r.Texto == "Você deseja confirmar a sua consulta de 20/11 às 09:30?"
                && r.Botoes.Select(b => b.Id).SequenceEqual(new[] { "acao_sim", "acao_nao" })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SimConfirmaAConsultaEscolhidaENaoAUltimaEnviada()
    {
        var uso = Criar();
        await uso.ExecutarAsync(Botao(Escolha("confirmar", _primeira)));

        await uso.ExecutarAsync(Botao("acao_sim"));

        _primeira.Status.Should().Be(StatusAgendamento.Confirmado);
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
        await _amplimed.Received(1).AlterarStatusAsync(
            "57622", 1, StatusAmplimed.Confirmado, Arg.Any<CancellationToken>());
        await _amplimed.DidNotReceive().AlterarStatusAsync(
            "57622", 2, Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>());
        await _sleekFlow.Received(1).EnviarBotoesAsync(
            Arg.Is<EnvioBotoesRequest>(r =>
                r.Texto == "Consulta de 20/11 às 09:30 confirmada. Falta responder à outra consulta:"
                && r.Botoes.Select(b => b.Titulo).SequenceEqual(new[] { "Confirmar", "Reagendar", "Cancelar" })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConfirmarUmaComOutraPendenteMantemAEtiquetaDaConversa()
    {
        var uso = Criar();
        await uso.ExecutarAsync(Botao(Escolha("confirmar", _primeira)));

        await uso.ExecutarAsync(Botao("acao_sim"));

        await _sleekFlow.DidNotReceive().LimparAgendamentoEmCursoAsync(Fone, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NaoDepoisDeEscolherVoltaAPerguntaInicialDaMesmaConsulta()
    {
        var uso = Criar();
        await uso.ExecutarAsync(Botao(Escolha("cancelar", _segunda)));

        await uso.ExecutarAsync(Botao("acao_nao"));

        _segunda.AcaoPendenteConfirmacao.Should().BeNull();
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
        await _sleekFlow.Received(1).EnviarBotoesAsync(
            Arg.Is<EnvioBotoesRequest>(r =>
                r.Texto.Contains("consulta de 20/11 às 10:10")
                && r.Botoes.Select(b => b.Id).SequenceEqual(new[] { "confirmar", "remarcar", "cancelar" })),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SemBotoesAFalhaVaiParaARecepcaoEmVezDeAdivinhar()
    {
        _sleekFlow.EnviarBotoesAsync(Arg.Any<EnvioBotoesRequest>(), Arg.Any<CancellationToken>())
            .Returns(ResultadoEnvio.Falha("fora da janela"));

        await Criar().ExecutarAsync(Botao("confirmar"));

        await _sleekFlow.Received(1).TransferirParaAtendimentoAsync(
            Fone, Arg.Is<string>(n => n.Contains("2 consultas") && n.Contains("09:30") && n.Contains("10:10")),
            Arg.Any<CancellationToken>());
        _primeira.Status.Should().Be(StatusAgendamento.Agendado);
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
    }

    [Fact]
    public async Task ComUmaSoConsultaPendenteOBotaoAgeDiretoSemPerguntarQual()
    {
        _agendamentos.ListarAguardandoRespostaPorTelefoneAsync(Fone, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new[] { _segunda });

        await Criar().ExecutarAsync(Botao("confirmar"));

        _segunda.AcaoPendenteConfirmacao.Should().Be("confirmar");
        await _sleekFlow.DidNotReceive().EnviarBotoesAsync(
            Arg.Is<EnvioBotoesRequest>(r => r.Texto.Contains("consultas aguardando")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ToqueNaConsultaChegandoSoComoTextoEscolheAConsultaEMantemAAcao()
    {
        // O SleekFlow entrega só o título do botão ("20/11 10:10"), não o id escondido.
        var uso = Criar();
        await uso.ExecutarAsync(Botao("cancelar"));

        await uso.ExecutarAsync(Texto("20/11 10:10"));

        _segunda.AcaoPendenteConfirmacao.Should().Be("cancelar");
        _primeira.AcaoPendenteConfirmacao.Should().BeNull("a espera da escolha é limpa nas duas");
        await _sleekFlow.Received(1).EnviarBotoesAsync(
            Arg.Is<EnvioBotoesRequest>(r =>
                r.Texto == "Você deseja cancelar a sua consulta de 20/11 às 10:10?"
                && r.Botoes.Select(b => b.Id).SequenceEqual(new[] { "acao_sim", "acao_nao" })),
            Arg.Any<CancellationToken>());
        await _amplimed.DidNotReceive().AlterarStatusAsync(
            Arg.Any<string>(), Arg.Any<long>(), Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ToquePeloTextoSeguidoDeSimConfirmaSoAConsultaEscolhida()
    {
        var uso = Criar();
        await uso.ExecutarAsync(Botao("confirmar"));
        await uso.ExecutarAsync(Texto("20/11 09:30"));

        await uso.ExecutarAsync(Botao("acao_sim"));

        _primeira.Status.Should().Be(StatusAgendamento.Confirmado);
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
        await _amplimed.Received(1).AlterarStatusAsync(
            "57622", 1, StatusAmplimed.Confirmado, Arg.Any<CancellationToken>());
        await _amplimed.DidNotReceive().AlterarStatusAsync(
            "57622", 2, Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TextoDeHorarioSemPerguntaEmAbertoNaoAgeSobreNenhumaConsulta()
    {
        await Criar().ExecutarAsync(Texto("20/11 10:10"));

        _primeira.Status.Should().Be(StatusAgendamento.Agendado);
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
        await _amplimed.DidNotReceive().AlterarStatusAsync(
            Arg.Any<string>(), Arg.Any<long>(), Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------
    // Opção "Todas"
    // ------------------------------------------------------------------

    private async Task<ProcessarRespostaConfirmacaoUseCase> PerguntarTodasAsync(string acao, bool porTexto)
    {
        var uso = Criar();
        await uso.ExecutarAsync(Botao(acao));
        await uso.ExecutarAsync(porTexto ? Texto("Todas") : Botao(EscolhaTodas(acao)));
        return uso;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TodasPerguntaUmaVezSeTemCertezaSemAlterarNada(bool porTexto)
    {
        await PerguntarTodasAsync("confirmar", porTexto);

        await _sleekFlow.Received(1).EnviarBotoesAsync(
            Arg.Is<EnvioBotoesRequest>(r =>
                r.Texto.StartsWith("Você deseja confirmar as suas 2 consultas?")
                && r.Botoes.Select(b => b.Id).SequenceEqual(new[] { "acao_sim", "acao_nao" })),
            Arg.Any<CancellationToken>());
        _primeira.Status.Should().Be(StatusAgendamento.Agendado);
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
        _primeira.AcaoPendenteVigente(_t0, TimeSpan.FromHours(6)).Should().BeNull("é espera de Todas, não de uma consulta");
        await _amplimed.DidNotReceive().AlterarStatusAsync(
            Arg.Any<string>(), Arg.Any<long>(), Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SimDepoisDeTodasConfirmaAsDuasConsultas()
    {
        var uso = await PerguntarTodasAsync("confirmar", porTexto: false);

        await uso.ExecutarAsync(Botao("acao_sim"));

        _primeira.Status.Should().Be(StatusAgendamento.Confirmado);
        _segunda.Status.Should().Be(StatusAgendamento.Confirmado);
        await _amplimed.Received(1).AlterarStatusAsync(
            "57622", 1, StatusAmplimed.Confirmado, Arg.Any<CancellationToken>());
        await _amplimed.Received(1).AlterarStatusAsync(
            "57622", 2, StatusAmplimed.Confirmado, Arg.Any<CancellationToken>());
        await _sleekFlow.Received(1).EnviarTextoAsync(
            Fone, Arg.Is<string>(t => t.StartsWith("Pronto! Suas 2 consultas estão confirmadas")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NaoDepoisDeTodasNaoAlteraNada()
    {
        var uso = await PerguntarTodasAsync("cancelar", porTexto: false);

        await uso.ExecutarAsync(Botao("acao_nao"));

        _primeira.Status.Should().Be(StatusAgendamento.Agendado);
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
        _primeira.AcaoPendenteConfirmacao.Should().BeNull();
        _segunda.AcaoPendenteConfirmacao.Should().BeNull();
        await _sleekFlow.Received(1).EnviarBotoesAsync(
            Arg.Is<EnvioBotoesRequest>(r =>
                r.Texto == "Neste caso, o que você deseja fazer?"
                && r.Botoes.Select(b => b.Id).SequenceEqual(new[] { "confirmar", "remarcar", "cancelar" })),
            Arg.Any<CancellationToken>());
        await _amplimed.DidNotReceive().AlterarStatusAsync(
            Arg.Any<string>(), Arg.Any<long>(), Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SimDepoisDeTodasNoCancelarCancelaAsDuasConsultas()
    {
        var uso = await PerguntarTodasAsync("cancelar", porTexto: false);

        await uso.ExecutarAsync(Botao("acao_sim"));

        await _amplimed.Received(1).AlterarStatusAsync(
            "57622", 1, StatusAmplimed.Cancelado, Arg.Any<CancellationToken>());
        await _amplimed.Received(1).AlterarStatusAsync(
            "57622", 2, StatusAmplimed.Cancelado, Arg.Any<CancellationToken>());
        await _sleekFlow.Received(1).TransferirParaAtendimentoAsync(
            Fone, Arg.Is<string>(n => n.StartsWith("CANCELAMENTO de todas")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TodasSemPerguntaEmAbertoNaoAgeSobreNenhumaConsulta()
    {
        await Criar().ExecutarAsync(Texto("Todas"));

        _primeira.Status.Should().Be(StatusAgendamento.Agendado);
        _segunda.Status.Should().Be(StatusAgendamento.Agendado);
        await _amplimed.DidNotReceive().AlterarStatusAsync(
            Arg.Any<string>(), Arg.Any<long>(), Arg.Any<StatusAmplimed>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DepoisDeConfirmarUmaASobranteRecebeOBotaoMesmoComOutraConsultaAtivaSemTemplate()
    {
        // Regressão: com uma só consulta aguardando, o botão age sobre ela, e não sobre
        // outra consulta ativa do número que nunca recebeu o template.
        var semTemplate = Agendamento.DaAgenda(
            "57622", 9, _primeira.PacienteId, "Dra. Inesângela",
            new DateTimeOffset(2026, 11, 25, 12, 30, 0, TimeSpan.Zero), 30, StatusAgendamento.Agendado);
        _agendamentos.ObterAtivoMaisRecentePorTelefoneAsync(Fone, Arg.Any<CancellationToken>()).Returns(semTemplate);
        _agendamentos.ListarAguardandoRespostaPorTelefoneAsync(Fone, Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new[] { _segunda });

        var tratada = await Criar().ExecutarAsync(Botao("cancelar"));

        tratada.Should().BeTrue();
        _segunda.AcaoPendenteConfirmacao.Should().Be("cancelar");
    }
}
