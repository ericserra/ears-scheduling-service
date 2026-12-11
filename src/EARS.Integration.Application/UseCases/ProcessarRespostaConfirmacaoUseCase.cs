using System.Globalization;
using System.Text.Json;
using EARS.Integration.Application.Abstractions;
using EARS.Integration.Application.Dtos;
using EARS.Integration.Application.Options;
using EARS.Integration.Domain.Entities;
using EARS.Integration.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EARS.Integration.Application.UseCases;

/// <summary>
/// Módulo 2, passos 10 e 11: interpreta a resposta do paciente ao template de
/// véspera, atualiza o agendamento e devolve a mensagem adequada.
/// Nunca assume confirmação por inferência frágil — na dúvida, escala para humano.
/// </summary>
/// <remarks>
/// Escrever de volta na Amplimed usa dois endpoints distintos, e qual deles vale
/// depende da origem do agendamento (ver ADR 0003):
///
/// <list type="bullet">
/// <item><c>alterar-status-agendamento</c> exige o par (usuclin, idAgendamento)
/// da listagem da agenda. É o caminho do "Confirmado", e serve a qualquer
/// agendamento, inclusive os marcados no sistema da clínica.</item>
/// <item><c>cancelar-agendamento</c> aceita apenas o UUID da integração e só
/// funciona para o que foi marcado por aqui. A vantagem é que libera o horário
/// de volta para a escala; por isso é preferido no cancelamento e na
/// remarcação, com a alteração de status como alternativa.</item>
/// </list>
/// </remarks>
public sealed class ProcessarRespostaConfirmacaoUseCase(
    IAgendamentoRepository agendamentos,
    IConversaRepository conversas,
    IRelogio relogio,
    IAmplimedAgendamentoClient agendamentoClient,
    ISleekFlowClient sleekFlow,
    IMensagemLogRepository logs,
    IOutboxRepository outbox,
    CancelarAgendamentoUseCase cancelamento,
    IOptions<RegrasClinicaOptions> clinica,
    IUnitOfWork uow,
    ILogger<ProcessarRespostaConfirmacaoUseCase> logger)
{
    private readonly RegrasClinicaOptions _regras = clinica.Value;

    public const string TipoOutboxStatus = "amplimed.alterar-status-agendamento";
    public const string TipoOutboxCancelamento = "amplimed.cancelar-agendamento";

    public async Task<bool> ExecutarAsync(MensagemRecebida mensagem, CancellationToken ct = default)
    {
        // O botão do template não diz de qual consulta é. Com uma só pendente no
        // número não há dúvida; com mais de uma, o paciente escolhe, em vez de o
        // serviço agir sempre sobre a última confirmação enviada.
        var aguardando = await agendamentos
            .ListarAguardandoRespostaPorTelefoneAsync(mensagem.Telefone, relogio.AgoraUtc, ct);
        var varias = aguardando is { Count: > 1 };

        Agendamento? agendamento;

        if (varias)
        {
            var escolha = await EscolherConsultaAsync(aguardando, mensagem, ct);
            if (escolha is null) return true;

            (agendamento, mensagem) = escolha.Value;
        }
        else
        {
            // Com uma só consulta aguardando resposta, é ela. Buscar "a mais recente" podia
            // pegar outra consulta ativa do número que nunca recebeu o template (a
            // confirmação nula ordena primeiro) e o toque no botão era ignorado.
            agendamento = aguardando is { Count: 1 }
                ? aguardando[0]
                : await agendamentos.ObterAtivoMaisRecentePorTelefoneAsync(mensagem.Telefone, ct);
        }

        var outrasAguardando = varias ? aguardando.Count - 1 : 0;

        if (agendamento is null || agendamento.ConfirmacaoEnviadaEm is null)
        {
            // Ninguém mandou o template, mas o paciente escreveu "confirmar" (por
            // exemplo, respondendo a um lembrete que a clínica mandou por fora).
            // Só o confirmar explícito vale: "sim" e "1" são ambíguos fora do template.
            if (!ConfirmacaoExplicita(mensagem)) return false;

            // Em meio a um agendamento pelo bot, "confirmar" é a resposta ao
            // resumo do horário, e quem trata isso é o diálogo.
            if (await conversas.ObterAtivaPorTelefoneAsync(mensagem.Telefone, ct) is not null)
                return false;

            var ativos = await agendamentos.ListarAtivosFuturosPorTelefoneAsync(
                mensagem.Telefone, relogio.AgoraUtc, 2, ct);

            if (ativos.Count != 1)
            {
                await EncaminharConfirmacaoSemAlvoAsync(mensagem, ativos.Count, ct);
                return true;
            }

            agendamento = ativos[0];
        }

        RespostaConfirmacao resposta;

        if (agendamento.ConfirmacaoEnviadaEm is not null)
        {
            // Resposta ao nosso template: o botão não age no primeiro toque. Primeiro
            // vem "Você deseja ...?", e só o Sim executa; o Não volta à pergunta inicial.
            var decidida = await DecidirComSegundaConfirmacaoAsync(agendamento, mensagem, ct);
            if (decidida is null) return true;

            resposta = decidida.Value;
        }
        else
        {
            resposta = Interpretar(mensagem);
        }

        switch (resposta)
        {
            case RespostaConfirmacao.Confirmar:
                agendamento.Confirmar();
                await PropagarStatusAsync(agendamento, StatusAmplimed.Confirmado, ct);
                if (outrasAguardando == 0)
                    await sleekFlow.EnviarTextoAsync(mensagem.Telefone, "Consulta confirmada. Até breve!", ct);
                else
                    await EnviarComBotoesOuTextoAsync(
                        mensagem.Telefone,
                        $"Consulta de {Quando(agendamento)} confirmada. {FaltaResponder(outrasAguardando)}",
                        BotoesDeAcao, ComplementoDosBotoesDeAcao, ct);
                // Com outra consulta ainda esperando resposta, a etiqueta fica: é ela
                // que mantém a conversa da confirmação aberta. O job de expiração a
                // remove se o paciente não responder.
                if (outrasAguardando == 0)
                    await LiberarEtiquetaAsync(agendamento, mensagem.Telefone, ct);
                break;

            case RespostaConfirmacao.Cancelar:
                // Quem marca o status é o CancelarAgendamentoUseCase. Marcar
                // aqui antes faria ele ver o agendamento já cancelado e sair
                // sem avisar a Amplimed.
                await LiberarOuCancelarAsync(agendamento, "Cancelado pelo paciente via WhatsApp", ct);
                await sleekFlow.EnviarTextoAsync(mensagem.Telefone,
                    "Consulta cancelada. Se quiser remarcar, é só escrever por aqui.", ct);
                await sleekFlow.TransferirParaAtendimentoAsync(mensagem.Telefone,
                    $"CANCELAMENTO — {agendamento.ProfissionalNome} em {Hora(agendamento)}. Horário liberado.", ct);
                // A transferência já troca as etiquetas: tira a de agendamento em curso.
                agendamento.MarcarEtiquetaConfirmacaoRemovida();
                break;

            case RespostaConfirmacao.Remarcar:
                // Reagendar libera o horário atual na agenda (decisão da clínica): o
                // status local fica Remarcado (evita o lembrete da manhã) e a Amplimed
                // devolve o horário à escala.
                agendamento.MarcarRemarcado();
                await LiberarOuCancelarAsync(agendamento, "Reagendamento pedido pelo paciente via WhatsApp", ct);
                // Sem transferência nem etiqueta de recepção: a conversa volta ao menu.
                if (outrasAguardando == 0)
                    await sleekFlow.EnviarTextoAsync(mensagem.Telefone,
                        $"Certo! Sua consulta de {Quando(agendamento)} foi liberada. " +
                        "Para marcar um novo horário, é só escrever por aqui.", ct);
                else
                    await EnviarComBotoesOuTextoAsync(
                        mensagem.Telefone,
                        $"Certo! Sua consulta de {Quando(agendamento)} foi liberada. {FaltaResponder(outrasAguardando)}",
                        BotoesDeAcao, ComplementoDosBotoesDeAcao, ct);
                if (outrasAguardando == 0)
                    await LiberarEtiquetaAsync(agendamento, mensagem.Telefone, ct);
                break;

            default:
                logger.LogInformation(
                    "Resposta não compreendida para o agendamento {AgendamentoId}; escalando para atendimento humano.",
                    agendamento.Id);
                await sleekFlow.TransferirParaAtendimentoAsync(mensagem.Telefone,
                    $"Resposta não compreendida sobre a consulta de {Hora(agendamento)}: \"{mensagem.Texto}\"", ct);
                agendamento.MarcarEtiquetaConfirmacaoRemovida();
                break;
        }

        await RegistrarRecebidaAsync(agendamento, mensagem, ct);

        await uow.SalvarAsync(ct);
        return true;
    }

    // -----------------------------------------------------------------------
    // Mais de uma consulta aguardando resposta no mesmo número
    // -----------------------------------------------------------------------

    /// <summary>
    /// Id dos botões de "qual consulta?": <c>escolher:{acao}:{idDoAgendamentoSemHifens}</c>.
    /// Carrega a ação junto, então a escolha não depende de estado guardado.
    /// </summary>
    public const string PrefixoEscolha = "escolher:";

    /// <summary>
    /// Quantas consultas cabem nos botões (limite do WhatsApp é 3, e um deles é o "Todas").
    /// </summary>
    private const int MaximoDeOpcoes = 2;

    /// <summary>Final do id do botão "Todas": <c>escolher:{acao}:todas</c>.</summary>
    private const string IdTodas = "todas";

    /// <summary>
    /// Decide sobre qual consulta a mensagem age. Devolve <c>null</c> quando só foi
    /// preciso perguntar: a pergunta já saiu e nada mais a fazer agora.
    /// </summary>
    private async Task<(Agendamento Alvo, MensagemRecebida Mensagem)?> EscolherConsultaAsync(
        IReadOnlyList<Agendamento> aguardando, MensagemRecebida mensagem, CancellationToken ct)
    {
        // 0. Sim ou Não à pergunta "para todas as consultas?".
        if (InterpretarSimNao(mensagem) is { } simNaoTodas)
        {
            var agoraTodas = relogio.AgoraUtc;
            var alvosTodas = aguardando
                .Where(a => a.TodasPendenteVigente(agoraTodas, ValidadeDaPergunta) is not null)
                .ToList();

            if (alvosTodas.Count > 0)
            {
                var acaoTodas = AcaoParaResposta(alvosTodas[0].TodasPendenteVigente(agoraTodas, ValidadeDaPergunta)!);

                if (simNaoTodas && acaoTodas != RespostaConfirmacao.NaoCompreendida)
                    await ExecutarEmTodasAsync(alvosTodas, acaoTodas, mensagem, ct);
                else
                    await RecusarTodasAsync(alvosTodas, mensagem, ct);

                return null;
            }
        }

        // 0b. O paciente tocou em "Todas": pergunta uma vez se tem certeza.
        if (TentarLerTodas(mensagem, aguardando, out var acaoDeTodas))
        {
            await PerguntarSeQuerParaTodasAsync(aguardando, acaoDeTodas, mensagem, ct);
            return null;
        }

        // 1. O paciente tocou na consulta: segue o fluxo normal já com a ação dela,
        //    que ainda passa pela segunda confirmação (Sim ou Não).
        //    O SleekFlow entrega só o texto do botão, não o id: por isso a escolha também
        //    é reconhecida pelo título (a data e a hora), com a ação guardada na consulta.
        if (TentarLerEscolha(mensagem, aguardando, out var escolhida, out var acao)
            || TentarLerEscolhaPeloTitulo(mensagem, aguardando, out escolhida, out acao))
        {
            foreach (var a in aguardando) a.LimparEscolhaPendente();
            return (escolhida, mensagem with { BotaoPayload = acao, Texto = null });
        }

        // 2. Sim ou Não vale para a consulta cuja pergunta está aberta.
        if (InterpretarSimNao(mensagem) is not null)
        {
            var agora = relogio.AgoraUtc;
            var comPergunta = aguardando
                .Where(a => a.AcaoPendenteVigente(agora, ValidadeDaPergunta) is not null)
                .OrderByDescending(a => a.AcaoPendenteEm)
                .FirstOrDefault();

            if (comPergunta is not null) return (comPergunta, mensagem);
        }

        // 3. Confirmar, cancelar ou reagendar sem dizer qual consulta: pergunta.
        var resposta = Interpretar(mensagem);

        if (resposta is RespostaConfirmacao.Confirmar or RespostaConfirmacao.Cancelar or RespostaConfirmacao.Remarcar)
        {
            await PerguntarQualConsultaAsync(aguardando, resposta, mensagem.Telefone, ct);

            await logs.AdicionarAsync(new MensagemLog(
                mensagem.Telefone, TipoMensagem.Recebida, null,
                mensagem.BotaoPayload ?? mensagem.Texto ?? string.Empty,
                null, sucesso: true), ct);

            await uow.SalvarAsync(ct);
            return null;
        }

        // 4. Não entendemos: segue o caminho de sempre, que leva a recepção se insistir.
        return (aguardando[0], mensagem);
    }

    /// <summary>
    /// Reconhece o "Todas": pelo id do botão ou pelo texto do título (que é o que o
    /// SleekFlow entrega), com a ação guardada ao perguntar "qual consulta?".
    /// </summary>
    private bool TentarLerTodas(
        MensagemRecebida mensagem, IReadOnlyList<Agendamento> aguardando, out RespostaConfirmacao acao)
    {
        acao = RespostaConfirmacao.NaoCompreendida;

        var payload = mensagem.BotaoPayload?.Trim();
        if (payload is not null && payload.StartsWith(PrefixoEscolha, StringComparison.OrdinalIgnoreCase))
        {
            var partes = payload[PrefixoEscolha.Length..].Split(':');
            if (partes.Length != 2 || !string.Equals(partes[1], IdTodas, StringComparison.OrdinalIgnoreCase))
                return false;

            acao = AcaoParaResposta(partes[0].ToLowerInvariant());
            return acao != RespostaConfirmacao.NaoCompreendida;
        }

        if (string.IsNullOrWhiteSpace(mensagem.Texto)) return false;

        var texto = RegrasClinicaOptions.Normalizar(mensagem.Texto).Trim('.', '!', ' ');
        if (texto is not ("todas" or "todos" or "todas as consultas")) return false;

        var agora = relogio.AgoraUtc;
        var pendente = aguardando
            .Select(a => a.EscolhaPendenteVigente(agora, ValidadeDaPergunta))
            .FirstOrDefault(x => x is not null);
        if (pendente is null) return false;

        acao = AcaoParaResposta(pendente);
        return acao != RespostaConfirmacao.NaoCompreendida;
    }

    private static string Verbo(RespostaConfirmacao acao) => acao switch
    {
        RespostaConfirmacao.Confirmar => "confirmar",
        RespostaConfirmacao.Cancelar => "cancelar",
        _ => "reagendar"
    };

    private string Linhas(IEnumerable<Agendamento> consultas) =>
        string.Join("\n", consultas.Select(a =>
            $"• {Quando(a)}, {a.ProfissionalNome}" +
            (string.IsNullOrWhiteSpace(a.Paciente?.Nome) ? "" : $" ({a.Paciente!.Nome})")));

    private async Task PerguntarSeQuerParaTodasAsync(
        IReadOnlyList<Agendamento> aguardando, RespostaConfirmacao acao, MensagemRecebida mensagem, CancellationToken ct)
    {
        var agora = relogio.AgoraUtc;
        foreach (var a in aguardando) a.AguardarConfirmacaoDeTodas(NomeDaAcao(acao), agora);

        await EnviarComBotoesOuTextoAsync(
            mensagem.Telefone,
            $"Você deseja {Verbo(acao)} as suas {aguardando.Count} consultas?\n{Linhas(aguardando)}",
            [new BotaoResposta(BotaoSim, "Sim"), new BotaoResposta(BotaoNao, "Não")],
            "Responda SIM ou NÃO.", ct);

        await logs.AdicionarAsync(new MensagemLog(
            mensagem.Telefone, TipoMensagem.Recebida, null,
            mensagem.BotaoPayload ?? mensagem.Texto ?? string.Empty,
            null, sucesso: true), ct);

        await uow.SalvarAsync(ct);
    }

    private async Task RecusarTodasAsync(
        IReadOnlyList<Agendamento> alvos, MensagemRecebida mensagem, CancellationToken ct)
    {
        foreach (var a in alvos) a.LimparTodasPendente();

        await EnviarComBotoesOuTextoAsync(
            mensagem.Telefone,
            "Neste caso, o que você deseja fazer?",
            BotoesDeAcao, ComplementoDosBotoesDeAcao, ct);

        await logs.AdicionarAsync(new MensagemLog(
            mensagem.Telefone, TipoMensagem.Recebida, null,
            mensagem.BotaoPayload ?? mensagem.Texto ?? string.Empty,
            null, sucesso: true), ct);

        await uow.SalvarAsync(ct);
    }

    /// <summary>Aplica a ação a todas as consultas aguardando, com uma só resposta ao paciente.</summary>
    private async Task ExecutarEmTodasAsync(
        IReadOnlyList<Agendamento> alvos, RespostaConfirmacao acao, MensagemRecebida mensagem, CancellationToken ct)
    {
        var telefone = mensagem.Telefone;
        var linhas = Linhas(alvos);
        var resumo = string.Join("; ", alvos.Select(a => $"{a.ProfissionalNome} em {Hora(a)}"));

        foreach (var a in alvos)
        {
            a.LimparAcaoPendente();
            a.ZerarRespostasNaoEntendidas();
        }

        switch (acao)
        {
            case RespostaConfirmacao.Confirmar:
                foreach (var a in alvos)
                {
                    a.Confirmar();
                    await PropagarStatusAsync(a, StatusAmplimed.Confirmado, ct);
                }

                await sleekFlow.EnviarTextoAsync(telefone,
                    $"Pronto! Suas {alvos.Count} consultas estão confirmadas:\n{linhas}\nAté breve!", ct);
                await LiberarEtiquetaAsync(alvos[0], telefone, ct);
                foreach (var a in alvos.Skip(1)) a.MarcarEtiquetaConfirmacaoRemovida();
                break;

            case RespostaConfirmacao.Cancelar:
                foreach (var a in alvos)
                    await LiberarOuCancelarAsync(a, "Cancelado pelo paciente via WhatsApp", ct);

                await sleekFlow.EnviarTextoAsync(telefone,
                    $"Suas {alvos.Count} consultas foram canceladas:\n{linhas}\n" +
                    "Se quiser remarcar, é só escrever por aqui.", ct);
                await sleekFlow.TransferirParaAtendimentoAsync(telefone,
                    $"CANCELAMENTO de todas as consultas — {resumo}. Horários liberados.", ct);
                foreach (var a in alvos) a.MarcarEtiquetaConfirmacaoRemovida();
                break;

            default:
                foreach (var a in alvos)
                {
                    a.MarcarRemarcado();
                    await LiberarOuCancelarAsync(a, "Reagendamento pedido pelo paciente via WhatsApp", ct);
                }

                await sleekFlow.EnviarTextoAsync(telefone,
                    $"Certo! Suas {alvos.Count} consultas foram liberadas:\n{linhas}\n" +
                    "Para marcar novos horários, é só escrever por aqui.", ct);
                await LiberarEtiquetaAsync(alvos[0], telefone, ct);
                foreach (var a in alvos.Skip(1)) a.MarcarEtiquetaConfirmacaoRemovida();
                break;
        }

        await RegistrarRecebidaAsync(alvos[0], mensagem, ct);
        await uow.SalvarAsync(ct);
    }

    private static bool TentarLerEscolha(
        MensagemRecebida mensagem, IReadOnlyList<Agendamento> aguardando,
        out Agendamento escolhida, out string acao)
    {
        escolhida = null!;
        acao = string.Empty;

        var payload = mensagem.BotaoPayload?.Trim();
        if (payload is null || !payload.StartsWith(PrefixoEscolha, StringComparison.OrdinalIgnoreCase))
            return false;

        var partes = payload[PrefixoEscolha.Length..].Split(':');
        if (partes.Length != 2 || !Guid.TryParseExact(partes[1], "N", out var id)) return false;

        var nomeDaAcao = partes[0].ToLowerInvariant();
        if (AcaoParaResposta(nomeDaAcao) == RespostaConfirmacao.NaoCompreendida) return false;

        var alvo = aguardando.FirstOrDefault(a => a.Id == id);
        if (alvo is null) return false;

        escolhida = alvo;
        acao = nomeDaAcao;
        return true;
    }

    /// <summary>
    /// Reconhece o toque na consulta pelo título do botão ("20/11 09:30", ou "2) 20/11 09:30"
    /// quando há horários repetidos). A ação vem do que ficou guardado ao perguntar.
    /// </summary>
    private bool TentarLerEscolhaPeloTitulo(
        MensagemRecebida mensagem, IReadOnlyList<Agendamento> aguardando,
        out Agendamento escolhida, out string acao)
    {
        escolhida = null!;
        acao = string.Empty;

        var texto = mensagem.Texto?.Trim();
        if (string.IsNullOrEmpty(texto)) return false;

        var opcoes = aguardando.Take(MaximoDeOpcoes).ToList();
        var agora = relogio.AgoraUtc;

        var numero = System.Text.RegularExpressions.Regex.Match(texto, @"^(\d)\)\s*(.+)$");
        if (numero.Success)
        {
            var indice = int.Parse(numero.Groups[1].Value) - 1;
            if (indice < 0 || indice >= opcoes.Count) return false;
            if (!string.Equals(Hora(opcoes[indice]), numero.Groups[2].Value.Trim(), StringComparison.Ordinal))
                return false;

            var porNumero = opcoes[indice].EscolhaPendenteVigente(agora, ValidadeDaPergunta);
            if (porNumero is null) return false;

            escolhida = opcoes[indice];
            acao = porNumero;
            return true;
        }

        var iguais = opcoes.Where(a => string.Equals(Hora(a), texto, StringComparison.Ordinal)).ToList();
        if (iguais.Count != 1) return false;

        var pendente = iguais[0].EscolhaPendenteVigente(agora, ValidadeDaPergunta);
        if (pendente is null || AcaoParaResposta(pendente) == RespostaConfirmacao.NaoCompreendida) return false;

        escolhida = iguais[0];
        acao = pendente;
        return true;
    }

    private async Task PerguntarQualConsultaAsync(
        IReadOnlyList<Agendamento> aguardando, RespostaConfirmacao acao, string telefone, CancellationToken ct)
    {
        var nomeDaAcao = NomeDaAcao(acao);
        var verbo = acao switch
        {
            RespostaConfirmacao.Confirmar => "confirmar",
            RespostaConfirmacao.Cancelar => "cancelar",
            _ => "reagendar"
        };

        var opcoes = aguardando.Take(MaximoDeOpcoes).ToList();

        // O toque no botão chega só como texto (a data e a hora): guarda a ação em cada
        // consulta aguardando (inclusive as sem botão próprio, que o "Todas" alcança) para
        // saber, na resposta, o que fazer com a escolhida.
        foreach (var a in aguardando) a.AguardarEscolhaDaConsulta(nomeDaAcao, relogio.AgoraUtc);

        var linhas = Linhas(aguardando);

        var titulos = opcoes.Select(Hora).ToList();
        var repetidos = titulos.Distinct().Count() < titulos.Count;

        var botoes = opcoes
            .Select((a, i) => new BotaoResposta(
                $"{PrefixoEscolha}{nomeDaAcao}:{a.Id:N}",
                repetidos ? $"{i + 1}) {titulos[i]}" : titulos[i]))
            .ToList();

        botoes.Add(new BotaoResposta($"{PrefixoEscolha}{nomeDaAcao}:{IdTodas}", "Todas"));

        var texto = $"Você tem {aguardando.Count} consultas aguardando resposta:\n{linhas}\n\n" +
                    $"Qual delas você quer {verbo}? Ou toque em Todas.";

        var envio = await sleekFlow.EnviarBotoesAsync(new EnvioBotoesRequest(telefone, texto, botoes), ct);
        if (envio is { Sucesso: true }) return;

        // Sem botões não há como escolher; a recepção resolve em vez de adivinharmos.
        logger.LogWarning(
            "Botões de escolha da consulta não saíram para {Telefone} ({Erro}); encaminhando à recepção.",
            telefone, envio?.Erro ?? "sem resposta");

        await sleekFlow.EnviarTextoAsync(telefone,
            "Recebi sua resposta! Nossa equipe vai conferir suas consultas e continuar com você por aqui.", ct);
        await sleekFlow.TransferirParaAtendimentoAsync(telefone,
            $"RESPOSTA À CONFIRMAÇÃO ({verbo}) — o paciente tem {aguardando.Count} consultas aguardando resposta " +
            "e não foi possível perguntar qual. Conferir com ele:\n" + linhas, ct);

        foreach (var a in aguardando) a.MarcarEtiquetaConfirmacaoRemovida();
        await uow.SalvarAsync(ct);
    }

    private Task RegistrarRecebidaAsync(Agendamento agendamento, MensagemRecebida mensagem, CancellationToken ct) =>
        logs.AdicionarAsync(new MensagemLog(
            mensagem.Telefone, TipoMensagem.Recebida, null,
            mensagem.BotaoPayload ?? mensagem.Texto ?? string.Empty,
            agendamento.Id, sucesso: true), ct);

    // -----------------------------------------------------------------------
    // Segunda confirmação (failsafe contra clique errado)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Quanto tempo a pergunta "Você deseja ...?" espera pelo Sim. Depois disso, um
    /// "sim" solto não executa nada: o paciente é perguntado de novo.
    /// </summary>
    private static readonly TimeSpan ValidadeDaPergunta = TimeSpan.FromHours(6);

    /// <summary>
    /// Respostas seguidas que não entendemos antes de passar para a recepção. Abaixo
    /// disso o paciente continua no fluxo; sem limite, quem não consegue responder
    /// ficaria preso pedindo desculpa ao bot.
    /// </summary>
    public const int MaximoDeRespostasNaoEntendidas = 3;

    private const string DesculpaNaoEntendi = "Me desculpe, mas não entendi.";

    public const string BotaoSim = "acao_sim";
    public const string BotaoNao = "acao_nao";

    /// <summary>
    /// Devolve a ação a executar, ou <c>null</c> quando só houve pergunta: nada
    /// a fazer agora e a resposta ao paciente já foi enviada e registrada.
    /// </summary>
    private async Task<RespostaConfirmacao?> DecidirComSegundaConfirmacaoAsync(
        Agendamento agendamento, MensagemRecebida mensagem, CancellationToken ct)
    {
        var agora = relogio.AgoraUtc;
        var pendente = agendamento.AcaoPendenteVigente(agora, ValidadeDaPergunta);
        var simNao = InterpretarSimNao(mensagem);

        if (pendente is not null && simNao is true)
        {
            agendamento.LimparAcaoPendente();
            agendamento.ZerarRespostasNaoEntendidas();
            return AcaoParaResposta(pendente);
        }

        if (simNao is false || (pendente is null && EhBotaoDaSegundaConfirmacao(mensagem)))
        {
            // Não, ou o Sim de uma pergunta que já venceu: volta ao começo.
            agendamento.LimparAcaoPendente();
            agendamento.ZerarRespostasNaoEntendidas();
            await PerguntarOQueFazerAsync(agendamento, mensagem.Telefone, "Sem problemas!", ct);
            await RegistrarRecebidaAsync(agendamento, mensagem, ct);
            await uow.SalvarAsync(ct);
            return null;
        }

        var resposta = Interpretar(mensagem);

        if (resposta is RespostaConfirmacao.Confirmar or RespostaConfirmacao.Cancelar or RespostaConfirmacao.Remarcar)
        {
            agendamento.ZerarRespostasNaoEntendidas();
            agendamento.AguardarConfirmacaoDaAcao(NomeDaAcao(resposta), agora);
            await PerguntarSeTemCertezaAsync(agendamento, resposta, mensagem.Telefone, null, ct);
            await RegistrarRecebidaAsync(agendamento, mensagem, ct);
            await uow.SalvarAsync(ct);
            return null;
        }

        // Não entendemos. Urgência e pedido de atendente vão direto para a recepção; o
        // resto fica no fluxo: pede desculpa e repete a pergunta em que o paciente está.
        var querHumano = _regras.MencionaUrgencia(mensagem.Texto) || _regras.PedeAtendente(mensagem.Texto);

        if (querHumano
            || agendamento.RegistrarRespostaNaoEntendida() >= MaximoDeRespostasNaoEntendidas)
        {
            agendamento.LimparAcaoPendente();
            return resposta;
        }

        if (pendente is not null)
        {
            await PerguntarSeTemCertezaAsync(
                agendamento, AcaoParaResposta(pendente), mensagem.Telefone, DesculpaNaoEntendi, ct);
        }
        else
        {
            await PerguntarOQueFazerAsync(agendamento, mensagem.Telefone, DesculpaNaoEntendi, ct);
        }

        await RegistrarRecebidaAsync(agendamento, mensagem, ct);
        await uow.SalvarAsync(ct);
        return null;
    }

    private async Task PerguntarSeTemCertezaAsync(
        Agendamento agendamento, RespostaConfirmacao acao, string telefone, string? abertura, CancellationToken ct)
    {
        var verbo = acao switch
        {
            RespostaConfirmacao.Confirmar => "confirmar",
            RespostaConfirmacao.Cancelar => "cancelar",
            _ => "reagendar"
        };

        await EnviarComBotoesOuTextoAsync(
            telefone,
            $"{(abertura is null ? "" : abertura + " ")}Você deseja {verbo} a sua consulta de {Quando(agendamento)}?",
            [new BotaoResposta(BotaoSim, "Sim"), new BotaoResposta(BotaoNao, "Não")],
            "Responda SIM ou NÃO.", ct);
    }

    private Task PerguntarOQueFazerAsync(
        Agendamento agendamento, string telefone, string abertura, CancellationToken ct) =>
        EnviarComBotoesOuTextoAsync(
            telefone,
            $"{abertura} O que você prefere fazer com a consulta de {Quando(agendamento)}?",
            BotoesDeAcao, ComplementoDosBotoesDeAcao, ct);

    /// <summary>Os três botões de ação, na ordem que a clínica pediu.</summary>
    private static readonly BotaoResposta[] BotoesDeAcao =
    [
        new("confirmar", "Confirmar"),
        new("remarcar", "Reagendar"),
        new("cancelar", "Cancelar")
    ];

    private const string ComplementoDosBotoesDeAcao = "Responda confirmar, reagendar ou cancelar.";

    private static string FaltaResponder(int outras) => outras == 1
        ? "Falta responder à outra consulta:"
        : "Faltam as outras consultas:";

    /// <summary>
    /// Botões só valem dentro da janela de 24h, que o clique do paciente acabou de
    /// abrir. Se mesmo assim falharem, a pergunta vai como texto: sem resposta
    /// nenhuma o paciente ficaria sem saber que nada foi feito.
    /// </summary>
    private async Task EnviarComBotoesOuTextoAsync(
        string telefone, string texto, IReadOnlyList<BotaoResposta> botoes, string complemento, CancellationToken ct)
    {
        var envio = await sleekFlow.EnviarBotoesAsync(new EnvioBotoesRequest(telefone, texto, botoes), ct);
        if (envio is { Sucesso: true }) return;

        logger.LogWarning(
            "Botões da segunda confirmação não saíram para {Telefone} ({Erro}); enviando como texto.",
            telefone, envio?.Erro ?? "sem resposta");

        await sleekFlow.EnviarTextoAsync(telefone, $"{texto} {complemento}", ct);
    }

    private string Quando(Agendamento agendamento) =>
        relogio.ParaLocal(agendamento.InicioEm).ToString("dd/MM 'às' HH:mm", CultureInfo.InvariantCulture);

    private string Hora(Agendamento agendamento) =>
        relogio.ParaLocal(agendamento.InicioEm).ToString("dd/MM HH:mm", CultureInfo.InvariantCulture);

    private static bool EhBotaoDaSegundaConfirmacao(MensagemRecebida mensagem) =>
        !string.IsNullOrWhiteSpace(mensagem.BotaoPayload)
        && mensagem.BotaoPayload.Trim().ToLowerInvariant() is BotaoSim or BotaoNao;

    private static string NomeDaAcao(RespostaConfirmacao resposta) => resposta switch
    {
        RespostaConfirmacao.Confirmar => "confirmar",
        RespostaConfirmacao.Cancelar => "cancelar",
        _ => "remarcar"
    };

    private static RespostaConfirmacao AcaoParaResposta(string acao) => acao switch
    {
        "confirmar" => RespostaConfirmacao.Confirmar,
        "cancelar" => RespostaConfirmacao.Cancelar,
        "remarcar" => RespostaConfirmacao.Remarcar,
        _ => RespostaConfirmacao.NaoCompreendida
    };

    /// <summary>
    /// Sim ou não à segunda pergunta. Aceita o id do botão e o texto (o título do
    /// botão chega como texto em alguns canais). <c>null</c> = nem um nem outro.
    /// </summary>
    internal static bool? InterpretarSimNao(MensagemRecebida mensagem)
    {
        var bruto = !string.IsNullOrWhiteSpace(mensagem.BotaoPayload) ? mensagem.BotaoPayload : mensagem.Texto;
        if (string.IsNullOrWhiteSpace(bruto)) return null;

        var texto = RegrasClinicaOptions.Normalizar(bruto).Trim('.', '!', ' ');

        return texto switch
        {
            "acao_sim" or "sim" or "s" => true,
            "acao_nao" or "nao" or "n" => false,
            _ => null
        };
    }

    /// <summary>
    /// Confirmação que o sistema não consegue aplicar sozinho: nenhuma consulta
    /// futura neste número (cadastro sem CPF ou celular na Amplimed, por exemplo)
    /// ou mais de uma. Quem decide é a recepção, e o paciente não fica sem resposta.
    /// </summary>
    private async Task EncaminharConfirmacaoSemAlvoAsync(
        MensagemRecebida mensagem, int consultasEncontradas, CancellationToken ct)
    {
        var nota = consultasEncontradas == 0
            ? "CONFIRMAÇÃO — o paciente respondeu \"confirmar\", mas não há consulta futura vinculada a este número " +
              "no sistema (possível cadastro sem CPF ou celular na Amplimed). Confirmar manualmente na agenda."
            : "CONFIRMAÇÃO — o paciente respondeu \"confirmar\" e há mais de uma consulta futura neste número. " +
              "Confirmar manualmente, indicando qual.";

        logger.LogInformation(
            "Confirmação de {Telefone} sem alvo único ({Consultas} consulta(s)); encaminhada à recepção.",
            mensagem.Telefone, consultasEncontradas);

        await sleekFlow.EnviarTextoAsync(mensagem.Telefone,
            "Recebi sua confirmação! Nossa equipe vai conferir sua consulta e confirmar com você por aqui.", ct);
        await sleekFlow.TransferirParaAtendimentoAsync(mensagem.Telefone, nota, ct);

        await logs.AdicionarAsync(new MensagemLog(
            mensagem.Telefone, TipoMensagem.Recebida, null,
            mensagem.BotaoPayload ?? mensagem.Texto ?? string.Empty,
            null, sucesso: true), ct);

        await uow.SalvarAsync(ct);
    }

    /// <summary>
    /// Leva o status à agenda da clínica. Sem o par (usuclin, idAgendamento) —
    /// caso de agendamento criado pelo WhatsApp que ainda não apareceu em
    /// nenhum polling — o pedido vai para a outbox, para ser aplicado quando o
    /// par existir, em vez de sumir.
    /// </summary>
    private async Task PropagarStatusAsync(
        Agendamento agendamento, StatusAmplimed status, CancellationToken ct)
    {
        if (!agendamento.PodeAlterarStatusNaAmplimed())
        {
            logger.LogWarning(
                "Agendamento {AgendamentoId} ainda sem par (usuclin, idAgendamento); " +
                "status {Status} enfileirado na outbox.",
                agendamento.Id, status);

            await EnfileirarAsync(TipoOutboxStatus, new
            {
                agendamentoId = agendamento.Id,
                idIntegracao = agendamento.IdIntegracao,
                statusCode = (int)status
            }, ct);

            return;
        }

        var ok = await agendamentoClient.AlterarStatusAsync(
            agendamento.Usuclin!, agendamento.IdAgendamentoAmplimed!.Value, status, ct);

        if (!ok)
        {
            await EnfileirarAsync(TipoOutboxStatus, new
            {
                agendamentoId = agendamento.Id,
                usuclin = agendamento.Usuclin,
                idAgendamento = agendamento.IdAgendamentoAmplimed,
                statusCode = (int)status
            }, ct);
        }
    }

    /// <summary>
    /// Cancelamento e remarcação: prefere <c>cancelar-agendamento</c>, que
    /// devolve o horário à escala, e cai em alteração de status quando o
    /// agendamento não nasceu nesta integração.
    /// </summary>
    private async Task LiberarOuCancelarAsync(
        Agendamento agendamento, string motivo, CancellationToken ct)
    {
        // Remarcação não é cancelamento: o status equivalente na Amplimed é
        // Reagendado, e o horário sai da agenda do mesmo jeito.
        if (agendamento.Status == StatusAgendamento.Remarcado)
        {
            if (!agendamento.PodeCancelarNaAmplimed()
                || !await agendamentoClient.CancelarAsync(agendamento.IdIntegracao!, motivo, ct))
            {
                await PropagarStatusAsync(agendamento, StatusAmplimed.Reagendado, ct);
            }

            return;
        }

        // Cancelamento de verdade: um caminho só, compartilhado com o endpoint
        // da clínica e com o nó HTTP do Flow Builder.
        await cancelamento.ExecutarAsync(
            agendamento,
            new PedidoCancelamento(motivo, OrigemCancelamento.Paciente, AvisarPaciente: false),
            ct);
    }

    /// <summary>
    /// Consulta confirmada encerra a conversa: o paciente volta a ter o menu.
    /// Cancelamento, remarcação e resposta não compreendida passam pela
    /// transferência para a recepção, que já troca as etiquetas.
    /// </summary>
    private async Task LiberarEtiquetaAsync(Agendamento agendamento, string telefone, CancellationToken ct)
    {
        if (!agendamento.EtiquetaConfirmacaoAplicada) return;

        if (await sleekFlow.LimparAgendamentoEmCursoAsync(telefone, ct))
        {
            agendamento.MarcarEtiquetaConfirmacaoRemovida();
            return;
        }

        // Fica marcada de propósito: o job de expiração tenta de novo.
        logger.LogError(
            "Não foi possível remover a etiqueta de agendamento em curso de {Telefone} após a confirmação.",
            telefone);
    }

    private Task EnfileirarAsync(string tipo, object payload, CancellationToken ct) =>
        outbox.AdicionarAsync(new OutboxMessage(tipo, JsonSerializer.Serialize(payload)), ct);

    private static bool ConfirmacaoExplicita(MensagemRecebida mensagem)
    {
        if (!string.IsNullOrWhiteSpace(mensagem.BotaoPayload))
            return mensagem.BotaoPayload.Trim().Equals("confirmar", StringComparison.OrdinalIgnoreCase);

        var texto = (mensagem.Texto ?? string.Empty).Trim().ToLowerInvariant();
        return texto is "confirmar" or "confirmo" or "confirmado";
    }

    /// <summary>
    /// O botão é a fonte confiável. Texto livre só é aceito quando inequívoco;
    /// qualquer ambiguidade vira NaoCompreendida e vai para atendimento humano.
    /// </summary>
    private static RespostaConfirmacao Interpretar(MensagemRecebida mensagem)
    {
        if (!string.IsNullOrWhiteSpace(mensagem.BotaoPayload))
        {
            return mensagem.BotaoPayload.Trim().ToLowerInvariant() switch
            {
                "confirmar" => RespostaConfirmacao.Confirmar,
                "remarcar" or "reagendar" => RespostaConfirmacao.Remarcar,
                "cancelar" => RespostaConfirmacao.Cancelar,
                _ => RespostaConfirmacao.NaoCompreendida
            };
        }

        var texto = (mensagem.Texto ?? string.Empty).Trim().ToLowerInvariant();

        return texto switch
        {
            "1" or "sim" or "confirmo" or "confirmar" => RespostaConfirmacao.Confirmar,
            "2" or "remarcar" or "reagendar" => RespostaConfirmacao.Remarcar,
            "3" or "cancelar" => RespostaConfirmacao.Cancelar,
            _ => RespostaConfirmacao.NaoCompreendida
        };
    }
}
