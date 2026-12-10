using EARS.Integration.Application.Abstractions;
using EARS.Integration.Application.Dtos;
using EARS.Integration.Application.Options;
using EARS.Integration.Domain.Entities;
using EARS.Integration.Domain.Enums;
using EARS.Integration.Domain.ValueObjects;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EARS.Integration.Application.UseCases;

/// <summary>
/// Módulo 2, passos 6 e 7: varre as consultas de D+1 e dispara o template
/// de confirmação. A origem da lista depende da Cláusula 3ª do contrato.
/// </summary>
public sealed class EnviarConfirmacaoD1UseCase(
    IAgendamentoRepository agendamentos,
    SincronizarAgendaUseCase sincronizarAgenda,
    ISleekFlowClient sleekFlow,
    IOptOutRepository optOut,
    IMensagemLogRepository logs,
    IUnitOfWork uow,
    IRelogio relogio,
    IOptions<AutomacaoOptions> options,
    ILogger<EnviarConfirmacaoD1UseCase> logger)
{
    /// <summary>
    /// Impede o duplo clique: quem recebeu há menos que isso não recebe de novo
    /// no disparo pela agenda, a menos que o operador peça <c>reenviar</c>.
    /// </summary>
    private static readonly TimeSpan JanelaAntiDuplicidade = TimeSpan.FromHours(6);

    private readonly AutomacaoOptions _opcoes = options.Value;

    /// <summary>
    /// Disparo agendado: a agenda de amanhã, todos os elegíveis. Na sexta-feira cobre
    /// também sábado e domingo e, com eles, a segunda (ver <see cref="DiasAlvo"/>).
    /// Quem já recebeu num disparo anterior não recebe de novo: a elegibilidade exige
    /// que a confirmação ainda não tenha sido enviada.
    /// </summary>
    public async Task<int> ExecutarAsync(CancellationToken ct = default)
    {
        var enviados = 0;
        var falhas = new List<Exception>();

        foreach (var dia in DiasAlvo(relogio.HojeLocal, _opcoes.AntecipacaoFimDeSemana))
        {
            try
            {
                enviados += (await ExecutarParaDiaAsync(dia, new OpcoesDisparo(), ct)).Enviados;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Um dia com problema não pode impedir os seguintes (a segunda, por exemplo).
                logger.LogError(ex, "Falha na confirmação D-1 de {Dia}; seguindo para o próximo dia.", dia);
                falhas.Add(ex);
            }
        }

        if (falhas.Count > 0)
            throw new AggregateException("Falha em parte da varredura de confirmação D-1.", falhas);

        return enviados;
    }

    /// <summary>
    /// Dias que o disparo agendado cobre a partir de <paramref name="hoje"/>: só amanhã,
    /// exceto na sexta-feira, quando são sábado, domingo e segunda. Dias sem consulta
    /// simplesmente não geram envio. Com a antecipação desligada vale sempre só amanhã.
    /// </summary>
    public static IReadOnlyList<DateOnly> DiasAlvo(DateOnly hoje, bool antecipacaoFimDeSemana = true)
    {
        var dias = hoje.DayOfWeek == DayOfWeek.Friday && antecipacaoFimDeSemana ? 3 : 1;
        return Enumerable.Range(1, dias).Select(hoje.AddDays).ToList();
    }

    /// <summary>
    /// Disparo para um dia escolhido. É o que o endpoint administrativo usa para
    /// testar sem esperar o cron e sem atingir a agenda inteira: dá para limitar
    /// por telefone, simular (nada sai) e reenviar a quem já recebeu.
    /// </summary>
    public async Task<ResultadoDisparo> ExecutarParaDiaAsync(
        DateOnly dia, OpcoesDisparo opcoes, CancellationToken ct = default)
    {
        var (alvos, agendadosNaAgenda, descartados) = await ObterAgendamentosAsync(dia, opcoes.ValidarNaAgenda, ct);
        var itens = new List<ItemDisparo>();
        var enviados = 0;

        foreach (var agendamento in alvos)
        {
            var telefone = agendamento.Paciente?.Telefone;

            // Fora do filtro não entra nem no relatório: o teste é sobre quem foi pedido.
            if (opcoes.Telefones is not null
                && (string.IsNullOrWhiteSpace(telefone) || !opcoes.Telefones.Contains(telefone)))
                continue;

            void Registrar(string situacao) => itens.Add(new ItemDisparo(
                agendamento.Id,
                agendamento.Paciente?.Nome ?? "(sem paciente)",
                telefone,
                agendamento.InicioEm,
                situacao));

            string? motivoDeExclusao;
            var jaRecebeuEm = agendamento.ConfirmacaoEnviadaEm;

            if (opcoes.ValidarNaAgenda)
            {
                // A agenda da clínica é quem diz se a consulta ainda não foi confirmada.
                // Ter recebido a mensagem antes não impede um novo envio — só o guarda abaixo.
                motivoDeExclusao = MotivoDeExclusaoPelaAgenda(agendamento, agendadosNaAgenda!, opcoes.Reenviar);
            }
            else
            {
                var elegivel = opcoes.Reenviar
                    ? agendamento.Status == StatusAgendamento.Agendado
                    : agendamento.ElegivelParaConfirmacao();

                motivoDeExclusao = elegivel ? null
                    : jaRecebeuEm is { } enviadaEm
                        ? $"ignorado: confirmação já enviada em {enviadaEm:dd/MM HH:mm} UTC (use reenviar=true)"
                        : $"ignorado: status {agendamento.Status}";
            }

            if (motivoDeExclusao is not null)
            {
                Registrar(motivoDeExclusao);
                continue;
            }

            if (string.IsNullOrWhiteSpace(telefone))
            {
                logger.LogWarning("Agendamento {Id} sem telefone; ignorado.", agendamento.Id);
                Registrar("ignorado: paciente sem telefone");
                continue;
            }

            if (await optOut.EstaDescadastradoAsync(telefone, ct))
            {
                logger.LogInformation("Telefone descadastrado; envio suprimido para o agendamento {Id}.", agendamento.Id);
                Registrar("ignorado: telefone descadastrado");
                continue;
            }

            if (opcoes.Simular)
            {
                Registrar(jaRecebeuEm is { } antes
                    ? $"simulado: seria enviado, nada saiu (já recebeu em {antes:dd/MM HH:mm} UTC)"
                    : "simulado: seria enviado, nada saiu");
                continue;
            }

            var inicioLocal = relogio.ParaLocal(agendamento.InicioEm);

            // O template não menciona especialidade nem motivo da consulta (Cláusula 13ª, § 2º).
            var request = new EnvioTemplateRequest(
                telefone,
                _opcoes.Templates.Confirmacao,
                new List<VariavelTemplate>
                {
                    new("nome", PrimeiroNome(agendamento.Paciente!.Nome)),
                    new("profissional", agendamento.ProfissionalNome),
                    new("data", inicioLocal.ToString("dd/MM")),
                    new("hora", inicioLocal.ToString("HH:mm"))
                });

            var resultado = await sleekFlow.EnviarTemplateAsync(request, ct);

            await logs.AdicionarAsync(new MensagemLog(
                telefone, TipoMensagem.EnviadaTemplate, _opcoes.Templates.Confirmacao,
                $"confirmacao D-1 · {inicioLocal:dd/MM HH:mm}",
                agendamento.Id, resultado.Sucesso, resultado.Erro), ct);

            if (resultado.Sucesso)
            {
                agendamento.MarcarConfirmacaoEnviada();
                enviados++;
                Registrar(jaRecebeuEm is { } anterior
                    ? $"enviado (já havia recebido em {anterior:dd/MM HH:mm} UTC)"
                    : "enviado");

                await MarcarEtiquetaAsync(agendamento, telefone, ct);
            }
            else
            {
                logger.LogError("Falha ao enviar confirmação do agendamento {Id}: {Erro}",
                    agendamento.Id, resultado.Erro);
                Registrar($"falha no envio: {resultado.Erro}");
            }
        }

        // Quem a agenda ainda mostra como Agendado mas não tem como receber a mensagem
        // (paciente sem CPF ou sem celular na Amplimed): a recepção confirma à mão.
        var contatoManual = (descartados ?? Array.Empty<DescartadoDaAgenda>())
            .Where(d => !string.IsNullOrWhiteSpace(d.Paciente)
                        && MapaStatus.DeTexto(d.StatusNaAgenda) == StatusAmplimed.Agendado)
            .ToList();

        // Teste filtrado por telefone e simulação não avisam a recepção: o aviso
        // é de um disparo de verdade sobre a agenda do dia.
        if (opcoes.AvisarRecepcao && !opcoes.Simular && opcoes.Telefones is null && contatoManual.Count > 0)
            await AvisarRecepcaoAsync(dia, contatoManual, ct);

        await uow.SalvarAsync(ct);
        logger.LogInformation(
            "Confirmação D-1 de {Dia} concluída: {Enviados} enviados de {Total} agendamentos{Simulacao}.",
            dia, enviados, alvos.Count, opcoes.Simular ? " (simulação)" : "");

        return new ResultadoDisparo(dia, opcoes.Simular, alvos.Count, enviados, itens, contatoManual);
    }

    /// <summary>
    /// Cenário A: concilia o espelho com a agenda da Amplimed antes de varrer,
    /// de modo que o disparo cobre consultas marcadas por qualquer canal.
    /// Cenário B: lê o espelho como está, cobrindo só o que veio pelo WhatsApp.
    ///
    /// No disparo agendado, falha na conciliação degrada para o espelho: melhor
    /// confirmar o que se sabe do que não confirmar nada. No disparo manual com
    /// <see cref="OpcoesDisparo.ValidarNaAgenda"/> não há degradação: a decisão é
    /// o status da agenda, então sem leitura fresca nada sai.
    /// </summary>
    private async Task<(IReadOnlyList<Agendamento> Alvos, IReadOnlySet<string>? Agendados,
        IReadOnlyList<DescartadoDaAgenda>? Descartados)> ObterAgendamentosAsync(
        DateOnly dia, bool exigirAgenda, CancellationToken ct)
    {
        IReadOnlySet<string>? agendados = null;
        IReadOnlyList<DescartadoDaAgenda>? descartados = null;

        if (exigirAgenda && !_opcoes.LeituraAgendaViaApi)
            throw new AgendaIndisponivelException(
                "Automacao__LeituraAgendaViaApi está desligada: sem ler a agenda da Amplimed " +
                "não há como validar o status das consultas.");

        if (_opcoes.LeituraAgendaViaApi)
        {
            try
            {
                var resultado = await sincronizarAgenda.ExecutarParaDiaAsync(dia, ct);
                agendados = resultado.AgendadosNaAgenda;
                descartados = resultado.Descartados;
                logger.LogInformation(
                    "Cenário A: agenda de {Dia} conciliada ({Lidos} lidos, {Criados} novos, " +
                    "{Desconhecidos} com status desconhecido).",
                    dia, resultado.Lidos, resultado.Criados, resultado.IgnoradosStatusDesconhecido);
            }
            catch (Exception ex) when (!exigirAgenda)
            {
                logger.LogError(ex,
                    "Conciliação da agenda de {Dia} falhou; seguindo com o espelho local.", dia);
            }
        }

        return (await agendamentos.ListarPorDiaAsync(dia, ct), agendados, descartados);
    }

    /// <summary>
    /// Avisa a recepção, por WhatsApp, de quem precisa de confirmação manual. A
    /// mensagem parte da empresa, então vai por template aprovado; a lista vai em
    /// uma só variável porque a Meta não aceita quebra de linha nelas. Falha aqui
    /// não desfaz o disparo: fica no log e na resposta do endpoint.
    /// </summary>
    private async Task AvisarRecepcaoAsync(
        DateOnly dia, IReadOnlyList<DescartadoDaAgenda> pacientes, CancellationToken ct)
    {
        if (!Telefone.TryCreate(_opcoes.TelefoneAvisoRecepcao, out var recepcao) || recepcao is null)
        {
            logger.LogWarning(
                "{Total} consulta(s) de {Dia} precisam de confirmação manual, mas Automacao__TelefoneAvisoRecepcao " +
                "não está configurado; a recepção não foi avisada.", pacientes.Count, dia);
            return;
        }

        const int limiteDaLista = 700;
        var itens = pacientes
            .Select(p => $"{p.Horario[^5..]} {p.Paciente!.Trim()}")
            .ToList();

        var lista = new System.Text.StringBuilder();
        var incluidos = 0;
        foreach (var item in itens)
        {
            var trecho = (incluidos == 0 ? "" : "; ") + item;
            if (lista.Length + trecho.Length > limiteDaLista) break;
            lista.Append(trecho);
            incluidos++;
        }

        if (incluidos < itens.Count)
            lista.Append($"; e mais {itens.Count - incluidos}");

        var request = new EnvioTemplateRequest(
            recepcao.Value,
            _opcoes.Templates.AvisoRecepcao,
            new List<VariavelTemplate>
            {
                new("quantidade", pacientes.Count.ToString()),
                new("dia", dia.ToString("dd/MM")),
                new("lista", lista.ToString()),
            });

        var resultado = await sleekFlow.EnviarTemplateAsync(request, ct);

        await logs.AdicionarAsync(new MensagemLog(
            recepcao.Value, TipoMensagem.EnviadaTemplate, _opcoes.Templates.AvisoRecepcao,
            $"aviso à recepção · {pacientes.Count} consulta(s) de {dia:dd/MM} sem contato",
            null, resultado.Sucesso, resultado.Erro), ct);

        if (!resultado.Sucesso)
            logger.LogError("Falha ao avisar a recepção sobre {Total} consulta(s) de {Dia}: {Erro}",
                pacientes.Count, dia, resultado.Erro);
    }

    /// <summary>
    /// Regra do disparo geral: manda quem a agenda ainda mostra como "Agendado".
    /// Devolve o motivo da exclusão, ou <c>null</c> se o agendamento deve receber.
    /// </summary>
    private string? MotivoDeExclusaoPelaAgenda(
        Agendamento agendamento, IReadOnlySet<string> agendadosNaAgenda, bool reenviar)
    {
        // Já respondeu pelo WhatsApp (confirmou, cancelou, remarcou): a resposta vale
        // mais que a agenda, que pode ainda não ter recebido a atualização.
        if (agendamento.RespondidoEm is not null)
            return $"ignorado: paciente já respondeu ({agendamento.Status})";

        // NaoConfirmado é só nosso: na agenda a consulta segue "Agendado", e é
        // justamente quem precisa receber de novo.
        if (agendamento.Status is not (StatusAgendamento.Agendado or StatusAgendamento.NaoConfirmado))
            return $"ignorado: status {agendamento.Status}";

        if (!agendadosNaAgenda.Contains(
                ResultadoSincronizacao.Chave(agendamento.Usuclin, agendamento.IdAgendamentoAmplimed)))
            return "ignorado: a agenda não mostra esta consulta como Agendado (já confirmada, cancelada, bloqueada ou fora da agenda)";

        if (!reenviar
            && agendamento.ConfirmacaoEnviadaEm is { } enviadaEm
            && relogio.AgoraUtc - enviadaEm < JanelaAntiDuplicidade)
            return $"ignorado: confirmação enviada há pouco, em {enviadaEm:dd/MM HH:mm} UTC (use reenviar=true)";

        return null;
    }

    /// <summary>
    /// O fluxo do webhook só dispara para contato com a etiqueta de agendamento
    /// em curso. Sem ela, a resposta aos botões do template cai no menu. O envio
    /// já saiu, então a falha aqui não desfaz nada: fica no log para a recepção.
    /// </summary>
    private async Task MarcarEtiquetaAsync(Agendamento agendamento, string telefone, CancellationToken ct)
    {
        if (await sleekFlow.MarcarAgendamentoEmCursoAsync(telefone, ct))
        {
            agendamento.MarcarEtiquetaConfirmacaoAplicada();
            return;
        }

        logger.LogError(
            "Confirmação enviada para {Telefone}, mas a etiqueta de agendamento em curso não foi aplicada. " +
            "A resposta aos botões pode não chegar ao fluxo do webhook.",
            telefone);
    }

    private static string PrimeiroNome(string nomeCompleto) =>
        nomeCompleto.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? nomeCompleto;
}

/// <summary>Como um disparo manual deve se comportar.</summary>
/// <param name="Telefones">Só estes números (já normalizados). <c>null</c> = todos os elegíveis do dia.</param>
/// <param name="Simular">Percorre e relata, mas não envia nada nem grava.</param>
/// <param name="Reenviar">Inclui quem já recebeu a confirmação, para repetir um teste.</param>
/// <param name="ValidarNaAgenda">
/// Decide pelo status da agenda da Amplimed, lido na hora: recebe quem ainda está
/// "Agendado" lá, tenha ou não recebido antes. Exige a leitura da agenda; se ela
/// falhar, o disparo aborta em vez de usar dados velhos.
/// </param>
/// <param name="AvisarRecepcao">
/// Avisa a recepção, por WhatsApp, de quem precisa de confirmação manual. Só vale
/// em disparo real e sem filtro de telefone.
/// </param>
public sealed record OpcoesDisparo(
    IReadOnlySet<string>? Telefones = null,
    bool Simular = false,
    bool Reenviar = false,
    bool ValidarNaAgenda = false,
    bool AvisarRecepcao = true);

/// <summary>A agenda da clínica não pôde ser lida, e a operação depende dela.</summary>
public sealed class AgendaIndisponivelException(string mensagem) : Exception(mensagem);

public sealed record ItemDisparo(
    Guid AgendamentoId,
    string Paciente,
    string? Telefone,
    DateTimeOffset InicioEm,
    string Situacao);

/// <param name="PrecisamContatoManual">
/// Consultas que a agenda mostra como Agendado, de paciente com nome, mas que o
/// sistema não consegue avisar: sem CPF ou sem celular na Amplimed.
/// </param>
public sealed record ResultadoDisparo(
    DateOnly Dia,
    bool Simulacao,
    int AgendamentosNoDia,
    int Enviados,
    IReadOnlyList<ItemDisparo> Itens,
    IReadOnlyList<DescartadoDaAgenda>? PrecisamContatoManual = null);
