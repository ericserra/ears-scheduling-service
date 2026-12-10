using System.Text.Json;
using System.Text.Json.Serialization;
using EARS.Integration.Application.Dtos;
using EARS.Integration.Application.UseCases;
using EARS.Integration.Domain.Enums;
using EARS.Integration.Domain.ValueObjects;
using EARS.Integration.Infrastructure.Clients;
using Microsoft.Extensions.Options;

namespace EARS.Integration.Api.Endpoints;

/// <summary>
/// Superfície que o SleekFlow consome.
/// </summary>
/// <remarks>
/// São duas portas, com papéis distintos (ver ADR 0004):
///
/// <list type="bullet">
/// <item><c>POST /webhooks/sleekflow/atendimento</c> — chamada pelo nó HTTP do
/// Flow Builder nos ramos 1 e 3 do menu. É o único jeito de o motor assumir a
/// conversa.</item>
/// <item><c>POST /webhooks/sleekflow</c> — mensagens recebidas. O motor só
/// trata as de quem já está em atendimento; o resto devolve 204 e segue com o
/// fluxo, porque o menu é do Flow Builder, não daqui.</item>
/// </list>
/// </remarks>
public static class WebhookEndpoints
{
    /// <summary>Corpo esperado do nó HTTP do Flow Builder.</summary>
    public sealed record IniciarAtendimentoCorpo(
        [property: JsonPropertyName("telefone")] string? Telefone,
        [property: JsonPropertyName("motivo")] string? Motivo,
        [property: JsonPropertyName("contatoId")] string? ContatoId,
        [property: JsonPropertyName("conversaId")] string? ConversaId,
        [property: JsonPropertyName("nome")] string? Nome);

    /// <summary>Corpo do nó HTTP de cancelamento do Flow Builder.</summary>
    public sealed record CancelarCorpo(
        [property: JsonPropertyName("telefone")] string? Telefone,
        [property: JsonPropertyName("motivo")] string? Motivo);

    public static void MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var grupo = app.MapGroup("/webhooks").WithTags("Webhooks");

        grupo.MapPost("/sleekflow/atendimento", async (
            IniciarAtendimentoCorpo corpo,
            HttpRequest request,
            IniciarAtendimentoUseCase useCase,
            IOptions<SleekFlowOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("Webhook.Atendimento");

            if (!AssinaturaValida(request, options.Value, logger))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(corpo.Telefone))
                return Results.BadRequest(new { erro = "telefone é obrigatório." });

            if (!TentarLerMotivo(corpo.Motivo, out var motivo))
            {
                return Results.BadRequest(new
                {
                    erro = "motivo inválido.",
                    aceitos = new[] { "agendar-consulta", "remarcar", "cancelar" },
                });
            }

            var resultado = await useCase.ExecutarAsync(
                new IniciarAtendimentoRequest(
                    corpo.Telefone!, motivo, corpo.ContatoId, corpo.ConversaId, corpo.Nome),
                ct);

            // 503 para o Flow Builder cair no ramo de erro e mandar à Recepção,
            // em vez de achar que o motor assumiu a conversa.
            return resultado.Aceito
                ? Results.Ok(resultado)
                : Results.Json(resultado, statusCode: StatusCodes.Status503ServiceUnavailable);
        })
        .WithName("IniciarAtendimento")
        .WithSummary("Entrega a conversa ao motor, a partir dos ramos 1 e 3 do menu.");

        // Cancelamento pedido pelo Flow Builder, para o ramo em que o paciente
        // escolhe cancelar antes de o motor assumir a conversa.
        grupo.MapPost("/sleekflow/cancelar", async (
            CancelarCorpo corpo,
            HttpRequest request,
            CancelarAgendamentoUseCase cancelamento,
            IOptions<SleekFlowOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("Webhook.Cancelamento");

            if (!AssinaturaValida(request, options.Value, logger))
                return Results.Unauthorized();

            if (string.IsNullOrWhiteSpace(corpo.Telefone))
                return Results.BadRequest(new { erro = "telefone é obrigatório." });

            var resultado = await cancelamento.PorTelefoneAsync(
                corpo.Telefone!,
                new PedidoCancelamento(corpo.Motivo, OrigemCancelamento.FlowBuilder, AvisarPaciente: false),
                ct);

            // 404 quando não há o que cancelar: o fluxo deve seguir para a
            // Recepção em vez de dizer ao paciente que cancelou algo.
            return resultado.Cancelado
                ? Results.Ok(resultado)
                : Results.Json(resultado, statusCode: StatusCodes.Status404NotFound);
        })
        .WithName("CancelarPeloFlowBuilder")
        .WithSummary("Cancela o agendamento ativo do telefone informado.");

        grupo.MapPost("/sleekflow", async (
            HttpRequest request,
            ProcessarRespostaConfirmacaoUseCase confirmacao,
            ProcessarMensagemRecebidaUseCase atendimento,
            IOptions<SleekFlowOptions> options,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            var logger = loggerFactory.CreateLogger("Webhook.SleekFlow");

            if (!AssinaturaValida(request, options.Value, logger))
                return Results.Unauthorized();

            using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
            var mensagem = Normalizar(doc.RootElement);

            if (mensagem is null)
            {
                logger.LogInformation("Webhook ignorado: payload sem mensagem de paciente.");
                return Results.NoContent();
            }

            // A resposta ao template de véspera tem precedência.
            if (await confirmacao.ExecutarAsync(mensagem, ct))
                return Results.Ok(new { tratadoPor = "confirmacao" });

            // Sem atendimento em curso, a mensagem é do menu: o Flow Builder
            // resolve. Devolver 204 em vez de 200 deixa isso explícito nos
            // registros do SleekFlow.
            if (await atendimento.ExecutarAsync(mensagem, ct))
                return Results.Ok(new { tratadoPor = "atendimento" });

            // Sem este registro um 204 não deixa rastro: não dá para saber de quem
            // veio nem o que foi tocado ou escrito.
            logger.LogInformation(
                "Webhook sem tratamento (204): telefone {Telefone}, texto \"{Texto}\", botão \"{Botao}\".",
                mensagem.Telefone, mensagem.Texto, mensagem.BotaoPayload);

            return Results.NoContent();
        })
        .WithName("ReceberWebhookSleekFlow")
        .WithSummary("Recebe mensagens e respostas de botão encaminhadas pelo SleekFlow.");
    }

    /// <summary>
    /// Segredo compartilhado, comparado em tempo constante para não vazar o
    /// prefixo correto pelo tempo de resposta.
    /// </summary>
    /// <remarks>
    /// Segredo vazio REJEITA. Antes ele liberava, e o efeito em produção era
    /// uma porta pública sem autenticação nenhuma: qualquer um que achasse o
    /// domínio podia postar em /webhooks/sleekflow/atendimento, que recebe o
    /// telefone no corpo, e fazer o motor abrir conversa e mandar WhatsApp
    /// para um número qualquer. Falha de configuração agora derruba o webhook,
    /// que é barulhento e visível, em vez de abri-lo, que é silencioso.
    /// </remarks>
    private static bool AssinaturaValida(HttpRequest request, SleekFlowOptions opcoes, ILogger logger)
    {
        if (string.IsNullOrEmpty(opcoes.WebhookSecret))
        {
            logger.LogError(
                "Webhook rejeitado: SleekFlow__WebhookSecret não está configurado. " +
                "Enquanto estiver vazio, nenhuma mensagem do SleekFlow é aceita.");
            return false;
        }

        var recebido = request.Headers["X-SleekFlow-Signature"].ToString();

        var iguais = System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(recebido),
            System.Text.Encoding.UTF8.GetBytes(opcoes.WebhookSecret));

        if (!iguais) logger.LogWarning("Webhook rejeitado: assinatura inválida.");

        return iguais;
    }

    private static bool TentarLerMotivo(string? bruto, out MotivoAtendimento motivo)
    {
        motivo = MotivoAtendimento.AgendarConsulta;
        if (string.IsNullOrWhiteSpace(bruto)) return false;

        switch (bruto.Trim().ToLowerInvariant().Replace("_", "-"))
        {
            case "agendar-consulta" or "agendar" or "consulta":
                motivo = MotivoAtendimento.AgendarConsulta;
                return true;
            case "remarcar" or "remarcacao" or "reagendar":
                motivo = MotivoAtendimento.Remarcar;
                return true;
            case "cancelar" or "cancelamento":
                motivo = MotivoAtendimento.Cancelar;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Normaliza o payload do SleekFlow para o DTO interno.
    /// Ajustar os nomes dos campos conforme o contrato real do webhook na homologação.
    /// </summary>
    private static MensagemRecebida? Normalizar(JsonElement raiz)
    {
        // Dois formatos, de propósito.
        //
        // O plano: o nó HTTP do Flow Builder monta o corpo à mão, e o que ele
        // manda hoje é plano — telefone, mensagem, contatoId. Era este o
        // formato que faltava: a versão anterior só entendia o aninhado, então
        // toda mensagem de paciente virava 204 e sumia sem deixar rastro.
        //
        // O aninhado: é a forma do webhook nativo da SleekFlow, caso um dia a
        // integração passe por ele em vez do nó HTTP.
        var telefone = Texto(raiz, "telefone", "from", "phoneNumber", "whatsappPhoneNumber");
        var texto = Texto(raiz, "mensagem", "texto", "text", "messageContent");
        var botao = Texto(raiz, "botaoPayload", "buttonPayload", "payload", "quickReplyPayload");
        var contato = Texto(raiz, "contatoId", "contactId");
        var recebida = Instante(Texto(raiz, "recebidaEm", "createdAt", "timestamp"));

        if (raiz.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
        {
            telefone ??= Texto(msg, "from", "telefone", "phoneNumber");
            texto ??= Texto(msg, "text", "mensagem", "messageContent");
            botao ??= Texto(msg, "buttonPayload", "botaoPayload", "payload");
            recebida ??= Instante(Texto(msg, "createdAt", "timestamp", "recebidaEm"));
        }

        if (contato is null
            && raiz.TryGetProperty("contact", out var c)
            && c.ValueKind == JsonValueKind.Object)
        {
            contato = Texto(c, "id", "contactId");
        }

        // Sem telefone não dá para saber de quem é a mensagem. Sem conteúdo
        // nenhum também não há o que interpretar: é evento de sistema, não
        // resposta de paciente.
        if (string.IsNullOrWhiteSpace(telefone)) return null;
        if (string.IsNullOrWhiteSpace(texto) && string.IsNullOrWhiteSpace(botao)) return null;

        // O WhatsApp pode reportar o número sem o nono dígito; o cadastro guarda com ele.
        var numero = Telefone.TryCreate(telefone, out var normalizado) && normalizado is not null
            ? normalizado.Value
            : telefone!;

        return new MensagemRecebida(
            numero, contato, texto, botao, recebida ?? DateTimeOffset.UtcNow);
    }

    /// <summary>Primeiro nome de campo que existir e trouxer texto não vazio.</summary>
    private static string? Texto(JsonElement objeto, params string[] nomes)
    {
        if (objeto.ValueKind != JsonValueKind.Object) return null;

        foreach (var nome in nomes)
        {
            if (!objeto.TryGetProperty(nome, out var valor)) continue;

            var bruto = valor.ValueKind switch
            {
                JsonValueKind.String => valor.GetString(),
                JsonValueKind.Number => valor.ToString(),
                _ => null,
            };

            if (!string.IsNullOrWhiteSpace(bruto)) return bruto;
        }

        return null;
    }

    /// <summary>
    /// A data vem do SleekFlow em formato variável, e às vezes vem o
    /// marcador não substituído do Flow Builder. Não dá para deixar isso
    /// derrubar a mensagem inteira: na dúvida, agora.
    /// </summary>
    private static DateTimeOffset? Instante(string? bruto) =>
        DateTimeOffset.TryParse(bruto, out var quando) ? quando : null;
}
