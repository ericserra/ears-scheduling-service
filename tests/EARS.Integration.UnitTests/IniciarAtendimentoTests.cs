using EARS.Integration.Application.Abstractions;
using EARS.Integration.Application.Dtos;
using EARS.Integration.Application.Options;
using EARS.Integration.Application.UseCases;
using EARS.Integration.Domain.Entities;
using EARS.Integration.Domain.Enums;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace EARS.Integration.UnitTests;

/// <summary>
/// O Flow Builder pode mandar o celular sem o nono dígito. O webhook de mensagens
/// normaliza o número, então a conversa tem que nascer normalizada: senão a
/// resposta do paciente não a encontra e some sem resposta.
/// </summary>
public class IniciarAtendimentoTests
{
    private readonly IConversaRepository _conversas = Substitute.For<IConversaRepository>();
    private readonly IDialogoAtendimento _dialogo = Substitute.For<IDialogoAtendimento>();
    private readonly ISleekFlowClient _sleekFlow = Substitute.For<ISleekFlowClient>();
    private readonly IProntidaoIntegracao _prontidao = Substitute.For<IProntidaoIntegracao>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();

    private IniciarAtendimentoUseCase Criar()
    {
        _prontidao.Pronta.Returns(true);
        _sleekFlow.MarcarAgendamentoEmCursoAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);

        return new IniciarAtendimentoUseCase(
            _conversas, _dialogo, _sleekFlow, _prontidao, _uow,
            Options.Create(new AutomacaoOptions()), NullLogger<IniciarAtendimentoUseCase>.Instance);
    }

    [Theory]
    [InlineData("555194401861", "5551994401861")]
    [InlineData("5551994401861", "5551994401861")]
    [InlineData("+55 51 99440-1861", "5551994401861")]
    public async Task ConversaNasceComOTelefoneNormalizado(string entrada, string esperado)
    {
        Conversa? criada = null;
        _conversas.When(c => c.AdicionarAsync(Arg.Any<Conversa>(), Arg.Any<CancellationToken>()))
            .Do(c => criada = c.Arg<Conversa>());

        await Criar().ExecutarAsync(new IniciarAtendimentoRequest(entrada, MotivoAtendimento.AgendarConsulta));

        criada.Should().NotBeNull();
        criada!.Telefone.Should().Be(esperado);
        await _conversas.Received(1).ObterAtivaPorTelefoneAsync(esperado, Arg.Any<CancellationToken>());
        await _sleekFlow.Received().MarcarAgendamentoEmCursoAsync(esperado, Arg.Any<CancellationToken>());
    }
}
