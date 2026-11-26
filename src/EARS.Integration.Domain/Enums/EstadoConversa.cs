namespace EARS.Integration.Domain.Enums;

/// <summary>
/// Estados da máquina de conversa do motor.
/// </summary>
/// <remarks>
/// A ordem segue a coleta definida pela clínica: o que precisa e para quem
/// (idade), convênio, preferências da busca (médica, turno, dia da semana e a
/// partir de quando), nome e data de nascimento.
///
/// O CPF só entra quando nome e data de nascimento não resolvem o paciente na
/// Amplimed, para não acrescentar atrito a quem já é cadastrado.
/// </remarks>
public enum EstadoConversa
{
    Inicio = 0,

    /// <summary>Consulta para o próprio contato ou para outra pessoa.</summary>
    AguardandoParaQuem = 1,

    /// <summary>Idade do paciente: decide quais profissionais podem atender.</summary>
    AguardandoIdade = 2,

    AguardandoConvenio = 3,
    AguardandoDiaTurno = 4,
    AguardandoNomePaciente = 5,
    AguardandoDataNascimento = 6,

    /// <summary>Só quando nome e data de nascimento não desambiguam.</summary>
    AguardandoCpf = 7,

    AguardandoEscolhaHorario = 8,

    /// <summary>Ramo 3: exame fica com a Recepção, consulta segue pelo motor.</summary>
    AguardandoTipoRemarcacao = 9,

    /// <summary>Confirmação explícita antes de cancelar de fato.</summary>
    AguardandoConfirmacaoCancelamento = 10,

    /// <summary>
    /// Depois da data de nascimento. A Amplimed exige o sexo biológico no
    /// cadastrar-agendamento; o valor entra no fim da enum para não renumerar os
    /// estados já gravados no banco.
    /// </summary>
    AguardandoSexoBiologico = 11,

    /// <summary>
    /// Perguntas de preferência da busca de horários, em ordem: médica, turno,
    /// dia da semana e data inicial. Entram no fim da enum para não renumerar os
    /// estados já gravados; <see cref="AguardandoDiaTurno"/> segue valendo para
    /// as conversas que já estavam no meio dessa pergunta antes da mudança.
    /// </summary>
    AguardandoProfissional = 12,
    AguardandoTurno = 13,
    AguardandoDiaSemana = 14,
    AguardandoAPartirDe = 15,

    /// <summary>Nenhum horário na preferência: pergunta se pode ampliar a busca.</summary>
    AguardandoAmpliarBusca = 16,

    Concluida = 20,
    TransferidaParaHumano = 21,
    Expirada = 22
}
