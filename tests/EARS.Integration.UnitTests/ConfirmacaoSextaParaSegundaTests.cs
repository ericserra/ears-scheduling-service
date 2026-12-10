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
/// Regra de fim de semana do D-1: na sexta o alvo é a segunda e sábado e domingo
/// não disparam nada. Garante que a segunda é avisada na sexta e que ninguém
/// recebe duas vezes.
/// </summary>
public class ConfirmacaoSextaParaSegundaTests
{
    private static readonly DateOnly Sexta = new(2026, 11, 20);
    private static readonly DateOnly Sabado = Sexta.AddDays(1);
    private static readonly DateOnly Domingo = Sexta.AddDays(2);
    private static readonly DateOnly Segunda = Sexta.AddDays(3);

    private readonly IAgendamentoRepository _agendamentos = Substitute.For<IAgendamentoRepository>();
    private readonly ISleekFlowClient _sleekFlow = Substitute.For<ISleekFlowClient>();
    private readonly IOptOutRepository _optOut = Substitute.For<IOptOutRepository>();
    private readonly IMensagemLogRepository _logs = Substitute.For<IMensagemLogRepository>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IRelogio _relogio = Substitute.For<IRelogio>();

    public ConfirmacaoSextaParaSegundaTests()
    {
        _relogio.ParaLocal(Arg.Any<DateTimeOffset>()).Returns(c => c.Arg<DateTimeOffset>().ToOffset(TimeSpan.FromHours(-3)));
        _sleekFlow.EnviarTemplateAsync(Arg.Any<EnvioTemplateRequest>(), Arg.Any<CancellationToken>())
            .Returns(ResultadoEnvio.Ok("msg-1"));
        _sleekFlow.MarcarAgendamentoEmCursoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(true);
        // Dias sem consulta: lista vazia.
        _agendamentos.ListarPorDiaAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Agendamento>());
    }

    private EnviarConfirmacaoD1UseCase Criar(bool antecipacao = true) => new(
        _agendamentos,
        null!, // só usado com LeituraAgendaViaApi, que aqui fica desligada
        _sleekFlow, _optOut, _logs, _uow, _relogio,
        Options.Create(new AutomacaoOptions { LeituraAgendaViaApi = false, AntecipacaoFimDeSemana = antecipacao }),
        NullLogger<EnviarConfirmacaoD1UseCase>.Instance);

    private static Agendamento ConsultaNaSegunda(string nome, string telefone, long id)
    {
        var paciente = new Paciente(nome, Telefone.Create(telefone));
        var agendamento = Agendamento.DaAgenda(
            "57622", id, paciente.Id, "Dra. Inesângela",
            new DateTimeOffset(2026, 11, 23, 12, 0, 0, TimeSpan.Zero), 30, StatusAgendamento.Agendado);
        typeof(Agendamento).GetProperty(nameof(Agendamento.Paciente))!.SetValue(agendamento, paciente);
        return agendamento;
    }

    [Theory]
    [InlineData("2026-11-16", new[] { "2026-11-17" })]  // segunda: só terça
    [InlineData("2026-11-19", new[] { "2026-11-20" })]  // quinta: só sexta
    [InlineData("2026-11-20", new[] { "2026-11-23" })]  // sexta: só a segunda
    [InlineData("2026-11-21", new string[0])]            // sábado: sem disparo
    [InlineData("2026-11-22", new string[0])]            // domingo: sem disparo
    public void DiasAlvoNaSemanaNoFimDeSemanaESextas(string hoje, string[] esperados) =>
        EnviarConfirmacaoD1UseCase.DiasAlvo(DateOnly.Parse(hoje))
            .Should().Equal(esperados.Select(d => DateOnly.Parse(d)));

    [Theory]
    [InlineData("2026-11-20", "2026-11-21")]
    [InlineData("2026-11-21", "2026-11-22")]
    [InlineData("2026-11-22", "2026-11-23")]
    public void ComARegraDesligadaVaiSempreSoAmanha(string hoje, string alvo) =>
        EnviarConfirmacaoD1UseCase.DiasAlvo(DateOnly.Parse(hoje), regraFimDeSemana: false)
            .Should().Equal(DateOnly.Parse(alvo));

    [Fact]
    public async Task NaSextaAConsultaDeSegundaRecebeAConfirmacao()
    {
        var consulta = ConsultaNaSegunda("Eric Serra", "5516997598594", 1);
        _relogio.HojeLocal.Returns(Sexta);
        _agendamentos.ListarPorDiaAsync(Segunda, Arg.Any<CancellationToken>()).Returns(new[] { consulta });

        var enviados = await Criar().ExecutarAsync();

        enviados.Should().Be(1);
        consulta.ConfirmacaoEnviadaEm.Should().NotBeNull();
        await _sleekFlow.Received(1).EnviarTemplateAsync(
            Arg.Is<EnvioTemplateRequest>(r => r.Telefone == consulta.Paciente!.Telefone),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NaSextaNaoVarreSabadoNemDomingo()
    {
        _relogio.HojeLocal.Returns(Sexta);

        await Criar().ExecutarAsync();

        await _agendamentos.DidNotReceive().ListarPorDiaAsync(Sabado, Arg.Any<CancellationToken>());
        await _agendamentos.DidNotReceive().ListarPorDiaAsync(Domingo, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("2026-11-21")]
    [InlineData("2026-11-22")]
    public async Task SabadoEDomingoNaoEnviamNada(string hoje)
    {
        var consulta = ConsultaNaSegunda("Eric Serra", "5516997598594", 1);
        _relogio.HojeLocal.Returns(DateOnly.Parse(hoje));
        _agendamentos.ListarPorDiaAsync(Arg.Any<DateOnly>(), Arg.Any<CancellationToken>()).Returns(new[] { consulta });

        var enviados = await Criar().ExecutarAsync();

        enviados.Should().Be(0);
        consulta.ConfirmacaoEnviadaEm.Should().BeNull();
        await _sleekFlow.DidNotReceive().EnviarTemplateAsync(
            Arg.Any<EnvioTemplateRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ComARegraDesligadaNaSextaASegundaNaoRecebe()
    {
        var consulta = ConsultaNaSegunda("Eric Serra", "5516997598594", 1);
        _relogio.HojeLocal.Returns(Sexta);
        _agendamentos.ListarPorDiaAsync(Segunda, Arg.Any<CancellationToken>()).Returns(new[] { consulta });

        var enviados = await Criar(antecipacao: false).ExecutarAsync();

        enviados.Should().Be(0);
        consulta.ConfirmacaoEnviadaEm.Should().BeNull();
    }
}
