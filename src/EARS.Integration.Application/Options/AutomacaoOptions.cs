namespace EARS.Integration.Application.Options;

/// <summary>
/// Parâmetros configuráveis sem alteração de código, conforme a proposta:
/// horário do disparo, prazo do lembrete e janela de envio.
/// </summary>
public sealed class AutomacaoOptions
{
    public const string SectionName = "Automacao";

    /// <summary>Fuso da clínica. Também usado para interpretar as datas da Amplimed,
    /// que vêm sem indicação de fuso (ex.: "2025-04-11T15:00:00").</summary>
    public string FusoHorario { get; set; } = "America/Sao_Paulo";

    /// <summary>
    /// Cron do disparo de confirmação D-1. Padrão: 10h30, de segunda a sexta (segunda a
    /// quinta confirmam o dia seguinte; a sexta confirma a segunda).
    /// </summary>
    public string CronConfirmacao { get; set; } = "0 30 10 ? * MON-FRI";

    /// <summary>
    /// Segundo disparo, só de sexta-feira, às 8h: a clínica quer a confirmação da segunda
    /// saindo cedo. Quem já recebeu não recebe de novo às 10h30. Vazio = sem segundo disparo.
    /// </summary>
    public string CronConfirmacaoSexta { get; set; } = "0 0 8 ? * FRI";

    /// <summary>
    /// Regra de fim de semana do D-1: na sexta-feira o disparo confirma as consultas da
    /// segunda, e sábado e domingo não têm disparo. Desligue com
    /// <c>Automacao__AntecipacaoFimDeSemana=false</c> para voltar ao "sempre só amanhã".
    /// </summary>
    public bool AntecipacaoFimDeSemana { get; set; } = true;

    /// <summary>Cron do lembrete único. Padrão: 7h30 todos os dias.</summary>
    public string CronLembrete { get; set; } = "0 30 7 * * ?";

    /// <summary>Cron do despachante de outbox. Padrão: a cada 5 minutos.</summary>
    public string CronOutbox { get; set; } = "0 0/5 * * * ?";

    /// <summary>
    /// Cron da expiração de conversas abandonadas. Não é higiene de banco:
    /// é o que devolve o menu a quem desistiu no meio do agendamento, tirando
    /// a etiqueta agendamento-em-curso. Padrão: a cada 10 minutos.
    /// </summary>
    public string CronExpiracaoConversa { get; set; } = "0 0/10 * * * ?";

    /// <summary>
    /// Cron do polling da agenda. A Amplimed não oferece webhook nesta
    /// integração, então conciliar a agenda depende de consulta periódica.
    /// Padrão: a cada 15 minutos.
    /// </summary>
    public string CronSincronizacaoAgenda { get; set; } = "0 0/15 * * * ?";

    /// <summary>Quantos dias à frente o polling da agenda cobre, contando hoje.</summary>
    public int DiasSincronizacaoAgenda { get; set; } = 2;

    /// <summary>Início da janela permitida para envio (hora local).</summary>
    public int JanelaEnvioInicioHora { get; set; } = 8;

    /// <summary>Fim da janela permitida para envio (hora local).</summary>
    public int JanelaEnvioFimHora { get; set; } = 20;

    /// <summary>
    /// Quantidade de opções de horário por página ofertada ao paciente; "outras
    /// datas" mostra a página seguinte.
    /// </summary>
    public int MaxHorariosOfertados { get; set; } = 10;

    /// <summary>Horizonte de busca de horários livres na oferta ao paciente, em dias.</summary>
    public int DiasHorizonteOferta { get; set; } = 30;

    /// <summary>Janela de inatividade após a qual a conversa expira.</summary>
    public TimeSpan ExpiracaoConversa { get; set; } = TimeSpan.FromHours(6);

    /// <summary>
    /// Quanto tempo a etiqueta de agendamento em curso fica no contato depois do
    /// envio da confirmação D-1, quando o paciente não responde. Passado o prazo,
    /// o job de expiração a remove e o menu volta a abrir. Padrão: 24 horas, o
    /// bastante para o D-1 das 10h30 ser respondido até a manhã seguinte.
    /// </summary>
    public TimeSpan ExpiracaoEtiquetaConfirmacao { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Teto de tentativas da outbox antes da falha definitiva.</summary>
    public int MaxTentativasOutbox { get; set; } = 8;

    /// <summary>
    /// Cláusula 3ª: define se a leitura da agenda usa a API da Amplimed
    /// (cenário A) ou apenas o espelho local (cenário B).
    ///
    /// Padrão <c>true</c> desde a verificação da documentação, que confirmou
    /// <c>listar-agendamentos</c> e <c>alterar-status-agendamento</c> — ver ADR 0002.
    /// Vira <c>false</c> só como degradação, se a clínica não liberar o usuclin
    /// ou a API ficar indisponível.
    /// </summary>
    public bool LeituraAgendaViaApi { get; set; } = true;

    /// <summary>
    /// Liga o Módulo 2 — confirmação de véspera e lembrete único.
    /// </summary>
    /// <remarks>
    /// Padrão <c>false</c>. O handoff da SleekFlow (20/10/2026) registra que a
    /// clínica ainda não decidiu se haverá lembretes automáticos e alerta para
    /// não duplicar os que ela já envia por outro meio. Ligar sem essa
    /// confirmação significa paciente recebendo dois avisos no primeiro dia,
    /// que é o erro mais caro de reverter: desfaz a confiança no canal.
    ///
    /// Com <c>false</c>, os jobs de confirmação e lembrete não são sequer
    /// registrados no Quartz. O polling da agenda continua, porque é dele que
    /// sai o par de identificadores da Amplimed (ADR 0003).
    /// </remarks>
    public bool ConfirmacaoAtiva { get; set; }

    /// <summary>
    /// Celular da recepção, com DDI (ex.: 5551999998888). Recebe o aviso das
    /// consultas que o disparo D-1 não consegue confirmar sozinho: paciente sem
    /// CPF ou sem celular na Amplimed. Vazio desliga o aviso, que então só
    /// aparece no log e na resposta do disparo.
    /// </summary>
    public string TelefoneAvisoRecepcao { get; set; } = string.Empty;

    public TemplatesOptions Templates { get; set; } = new();
}

public sealed class TemplatesOptions
{
    public string Confirmacao { get; set; } = "ears_confirmacao_consulta_v2";
    public string Lembrete { get; set; } = "ears_lembrete_confirmacao";
    public string AgendamentoRealizado { get; set; } = "ears_agendamento_confirmado";

    /// <summary>
    /// Aviso interno à recepção, com três variáveis: {{1}} quantidade, {{2}} dia
    /// (dd/MM) e {{3}} lista de horário e nome separados por ponto e vírgula.
    /// </summary>
    public string AvisoRecepcao { get; set; } = "ears_aviso_recepcao";
}
