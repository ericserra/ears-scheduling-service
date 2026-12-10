namespace EARS.Integration.Application.UseCases;

/// <summary>
/// O nome que vai na variável dos templates. A Meta recusa variável vazia depois que o
/// SleekFlow já aceitou o envio, então o paciente nunca recebe e o sistema registra
/// sucesso. Sem nome no cadastro, o template usa um tratamento neutro.
/// </summary>
public static class NomeParaTemplate
{
    public const string SemNome = "paciente";

    public static string PrimeiroNome(string? nomeCompleto) =>
        nomeCompleto?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? SemNome;
}
