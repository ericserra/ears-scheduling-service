namespace EARS.Integration.Application.Dtos;

/// <summary>Payload normalizado do webhook de mensagem recebida.</summary>
public sealed record MensagemRecebida(
    string Telefone,
    string? ContatoId,
    string? Texto,
    string? BotaoPayload,
    DateTimeOffset RecebidaEm);

/// <summary>
/// Parâmetro de template. O <see cref="Nome"/> é só para log e leitura: a
/// Meta casa os parâmetros por <em>posição</em>, então a ordem da lista é o
/// que importa.
/// </summary>
public sealed record VariavelTemplate(string Nome, string Valor);

public sealed record EnvioTemplateRequest(
    string Telefone,
    string TemplateNome,
    IReadOnlyList<VariavelTemplate> Variaveis,
    string? Idioma = null);

/// <summary>Botão de resposta rápida. O WhatsApp aceita no máximo três.</summary>
public sealed record BotaoResposta(string Id, string Titulo);

public sealed record EnvioBotoesRequest(
    string Telefone,
    string Texto,
    IReadOnlyList<BotaoResposta> Botoes);

public sealed record ResultadoEnvio(bool Sucesso, string? MensagemId, string? Erro)
{
    public static ResultadoEnvio Ok(string? id) => new(true, id, null);
    public static ResultadoEnvio Falha(string erro) => new(false, null, erro);
}

/// <summary>Um contato da SleekFlow que bate com uma das grafias do telefone.</summary>
/// <param name="Telefone">Só dígitos, como a SleekFlow guarda (com ou sem o nono dígito).</param>
public sealed record ContatoEncontrado(
    string Id,
    string Telefone,
    DateTimeOffset? UltimaMensagemDoPaciente,
    DateTimeOffset? UltimaMensagemDaClinica);

/// <summary>
/// Resultado da busca de contatos pelas duas grafias do telefone. <c>Falhou</c>
/// quando a API não respondeu como esperado: quem decide o destino trata isso
/// como "não sei" e mantém o telefone original.
/// </summary>
public sealed record ConsultaDeContatos(
    string Telefone,
    bool Falhou,
    string? Detalhe,
    IReadOnlyList<ContatoEncontrado> Contatos);

/// <summary>
/// Decide por qual grafia do telefone mandar. Celular brasileiro pode estar
/// salvo na SleekFlow com ou sem o nono dígito, conforme o WhatsApp do
/// paciente; mandar para a grafia errada cria um contato novo e uma conversa
/// separada da que a clínica já tem.
/// </summary>
public static class EscolhaDeContato
{
    public static string Escolher(string original, ConsultaDeContatos consulta)
    {
        if (consulta.Falhou || consulta.Contatos.Count == 0) return original;

        var grafias = consulta.Contatos.Select(c => c.Telefone).Distinct().ToList();

        // Só uma grafia existe: é por ela que o paciente já fala com a clínica.
        if (grafias.Count == 1) return grafias[0];

        // As duas existem: vale a que o paciente usou por último; sem data,
        // a que a clínica usou por último; e, empatado, o telefone original.
        return consulta.Contatos
            .OrderByDescending(c => c.UltimaMensagemDoPaciente ?? DateTimeOffset.MinValue)
            .ThenByDescending(c => c.UltimaMensagemDaClinica ?? DateTimeOffset.MinValue)
            .ThenByDescending(c => c.Telefone == original)
            .First()
            .Telefone;
    }
}
