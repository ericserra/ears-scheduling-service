#!/usr/bin/env bash
# Liga a confirmacao automatica (D-1 e lembrete) para TODOS os pacientes.
#
# Uso:
#   ears-confirmacao-ligar.sh            pede confirmacao e aplica
#   ears-confirmacao-ligar.sh --so-ver   mostra o estado e o que aconteceria, sem alterar nada
#   ears-confirmacao-ligar.sh --sim      aplica sem perguntar (uso em automacao)
#
# O que faz: troca confirmacao_ativa para true no terraform.tfvars, roda o
# terraform apply (o container da API e recriado, leva uns 20 a 40 segundos) e confere
# se a mudanca pegou. Nao faz deploy de codigo: mantem a versao que ja esta no ar.
# Nenhum segredo e impresso: a chave admin e lida do terraform.tfvars na hora.
set -euo pipefail

ALVO=true
PALAVRA=LIGAR
EARS_SRC="${EARS_SRC:-/opt/ears/src}"
EARS_TF="$EARS_SRC/infra/terraform"
EARS_API="${EARS_API:-https://ears.strenos.com.br}"
TFVARS="$EARS_TF/terraform.tfvars"
FUSO=America/Sao_Paulo

SO_VER=0; SEM_PERGUNTA=0
for a in "$@"; do
  case "$a" in
    --so-ver) SO_VER=1 ;;
    --sim)    SEM_PERGUNTA=1 ;;
    -h|--help) sed -n '2,12p' "$0"; exit 0 ;;
    *) echo "Opcao desconhecida: $a (use --so-ver, --sim ou --help)"; exit 2 ;;
  esac
done

falha() { echo "ERRO: $*" >&2; exit 1; }
info()  { echo "==> $*"; }

for c in curl python3 docker terraform; do
  command -v "$c" >/dev/null 2>&1 || falha "comando '$c' nao encontrado nesta maquina"
done
[ -f "$TFVARS" ] || falha "nao achei $TFVARS (esta na VPS certa?)"

ADMIN_KEY=$(grep -E '^[[:space:]]*admin_api_key' "$TFVARS" | head -1 | cut -d'"' -f2)
[ -n "$ADMIN_KEY" ] || falha "admin_api_key nao encontrada no terraform.tfvars"

# 1) env_extra nao pode sobrescrever a variavel (o terraform deixa o env_extra vencer)
if grep -nE 'Automacao__ConfirmacaoAtiva' "$TFVARS" >/dev/null 2>&1; then
  falha "o terraform.tfvars tem 'Automacao__ConfirmacaoAtiva' em env_extra. Isso sobrescreve a variavel confirmacao_ativa e o script nao teria efeito. Remova essa linha do env_extra e rode de novo."
fi

# 2) estado atual (arquivo e container)
ARQ=$(grep -E '^[[:space:]]*confirmacao_ativa[[:space:]]*=' "$TFVARS" | head -1 | sed -E 's/^[^=]*=[[:space:]]*//; s/#.*$//; s/[" ]//g' || true)
ARQ=${ARQ:-"(ausente, vale false)"}
CONT=$(docker exec ears-api printenv Automacao__ConfirmacaoAtiva 2>/dev/null | tr 'A-Z' 'a-z' || true)
CONT=${CONT:-"?"}
info "Estado atual: tfvars=$ARQ | container=$CONT | desejado=$ALVO"

if [ "$ARQ" = "$ALVO" ] && [ "$CONT" = "$ALVO" ]; then
  info "Ja esta assim. Nada a fazer."
  exit 0
fi
if [ "$ARQ" = "$ALVO" ] && [ "$CONT" != "$ALVO" ]; then
  info "O arquivo ja diz $ALVO mas o container nao. Vou aplicar para sincronizar."
fi

# 3) versao que esta no ar (o apply reaproveita; nao publica codigo novo)
CFG=$(curl -s --max-time 15 -H "X-Api-Key: $ADMIN_KEY" "$EARS_API/admin/config" || true)
VERSAO=$(printf '%s' "$CFG" | python3 -c 'import sys,json
try: print(json.load(sys.stdin).get("versao",""))
except Exception: print("")' )
[ -n "$VERSAO" ] || falha "nao consegui ler a versao no ar em $EARS_API/admin/config. Confira com: ears_saude"
LOCAL=$(git -C "$EARS_SRC" rev-parse --short HEAD 2>/dev/null || echo "?")
info "Versao no ar: $VERSAO (codigo baixado na VPS: $LOCAL)"
if [ "$VERSAO" != "$LOCAL" ]; then
  echo "    Aviso: a VPS tem codigo diferente do que esta no ar. Este script NAO faz deploy."
  echo "    Vou manter a versao $VERSAO. Para publicar o codigo novo use ears_deploy antes."
fi

# 3b) previa: o que o D-1 de amanha enviaria (simulacao, nao envia nada)
# Proximo disparo: hoje 10:30 se ainda for dia de semana e antes das 10:30; senao o proximo dia util.
# O alvo e o dia seguinte, exceto na sexta, quando e a segunda (sabado e domingo nao disparam).
DISP=0; HORA=$((10#$(TZ=$FUSO date +%H%M)))
if [ "$(TZ=$FUSO date +%u)" -le 5 ] && [ "$HORA" -lt 1030 ]; then DISP=0; else DISP=1; fi
while [ "$(TZ=$FUSO date -d "+$DISP day" +%u)" -gt 5 ]; do DISP=$((DISP+1)); done
if [ "$(TZ=$FUSO date -d "+$DISP day" +%u)" = 5 ]; then ALVO_DIA=$(TZ=$FUSO date -d "+$((DISP+3)) day" +%F); else ALVO_DIA=$(TZ=$FUSO date -d "+$((DISP+1)) day" +%F); fi
info "Previa do proximo disparo (consultas de $ALVO_DIA; simulacao, nao envia nada):"
SIM=$(curl -s --max-time 120 -X POST -H "X-Api-Key: $ADMIN_KEY" "$EARS_API/admin/confirmacao/disparar?dia=$ALVO_DIA&todos=true&simular=true" || true)
printf '%s' "$SIM" | python3 -c 'import sys,json
from collections import Counter
try:
    d=json.load(sys.stdin)
except Exception:
    print("    Nao consegui ler a simulacao. Rode ears_simular AAAA-MM-DD para ver o detalhe."); sys.exit(0)
g=lambda k: d.get(k, d.get(k[0].upper()+k[1:], "?"))
itens=g("itens") if isinstance(g("itens"),list) else []
rec=sum(1 for i in itens if str(i.get("situacao") or i.get("Situacao") or "").startswith("simulado"))
print("    Dia:", g("dia"), "| agendamentos no dia:", g("agendamentosNoDia"), "| receberiam mensagem:", rec)
m=g("precisamContatoManual"); m=len(m) if isinstance(m,list) else m
print("    Precisam de contato manual (sem telefone valido etc.):", m)
c=Counter((i.get("situacao") or i.get("Situacao") or "?") for i in itens)
for k,v in c.most_common(): print("      -", k, ":", v)'


# 4) cuidado com a hora do disparo
HHMM=$(TZ=$FUSO date +%H%M)
if { [ "$HHMM" -ge 1020 ] && [ "$HHMM" -le 1050 ]; } || { [ "$HHMM" -ge 730 ] && [ "$HHMM" -le 820 ]; }; then
  echo "    ATENCAO: sao $(TZ=$FUSO date +%H:%M), perto do horario dos jobs (07:30, 08:00 e 10:30)."
  echo "    Recriar o container agora pode interromper um disparo em andamento. O melhor e esperar passar."
fi

echo
echo "    O que muda ao ligar:"
echo "      - Vale para TODOS os pacientes com consulta no dia seguinte (sem filtro de telefone)."
echo "      - Liga os DOIS jobs: confirmacao D-1 (10:30, segunda a sexta; a sexta confirma a segunda e tambem dispara as 08:00) e lembrete (07:30)."
echo "      - Se ligar depois das 10:30, o primeiro D-1 sai so no proximo dia de disparo, as 10:30 (na sexta, 08:00 e 10:30).
echo "      - Sabado e domingo nao tem D-1.""
echo "      - As respostas dos pacientes aos botoes funcionam com o job ligado ou desligado."
echo


[ "$SO_VER" = 1 ] && { info "Modo --so-ver: nada foi alterado."; exit 0; }

# 5) confirmacao
if [ "$SEM_PERGUNTA" != 1 ]; then
  read -r -p "Digite $PALAVRA para confirmar (qualquer outra coisa cancela): " R
  [ "$R" = "$PALAVRA" ] || { info "Cancelado. Nada foi alterado."; exit 0; }
fi

# 6) backup e edicao do tfvars
BKP="$TFVARS.bak-$(date +%Y%m%d-%H%M%S)"
cp -p "$TFVARS" "$BKP"
chmod 600 "$BKP"
info "Backup do tfvars: $BKP"
if grep -qE '^[[:space:]]*confirmacao_ativa[[:space:]]*=' "$TFVARS"; then
  sed -i -E "s|^([[:space:]]*confirmacao_ativa[[:space:]]*=).*|\1 $ALVO|" "$TFVARS"
else
  printf '\nconfirmacao_ativa = %s\n' "$ALVO" >> "$TFVARS"
fi
info "tfvars atualizado: $(grep -E '^[[:space:]]*confirmacao_ativa' "$TFVARS" | head -1)"

# 7) terraform apply (restaura o tfvars se falhar)
info "Rodando terraform apply (recria o container da API)..."
if ! ( cd "$EARS_TF" && terraform apply -auto-approve -input=false -var="app_versao=$VERSAO" ); then
  cp -p "$BKP" "$TFVARS"
  falha "terraform apply falhou. O tfvars foi restaurado do backup. Veja a saida acima e rode ears_saude."
fi

# 8) espera a API voltar
info "Aguardando a API subir..."
OK=0
for i in $(seq 1 24); do
  CODE=$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 "$EARS_API/health" || true)
  if [ "$CODE" = "200" ]; then OK=1; break; fi
  sleep 5
done
[ "$OK" = 1 ] || falha "a API nao respondeu /health em 2 minutos. Rode: docker logs ears-api --tail 50"

# 9) confere
CONT2=$(docker exec ears-api printenv Automacao__ConfirmacaoAtiva 2>/dev/null | tr 'A-Z' 'a-z' || true)
NOAR=$(curl -s --max-time 15 -H "X-Api-Key: $ADMIN_KEY" "$EARS_API/admin/config" | python3 -c 'import sys,json
try:
    d=json.load(sys.stdin); a={k.lower():v for k,v in d.get("automacao",{}).items()}
    print(str(a.get("confirmacaoativa","?")).lower())
except Exception: print("?")' )
info "Container: $CONT2 | API (/admin/config): $NOAR"
if [ "$CONT2" != "$ALVO" ] || { [ "$NOAR" != "?" ] && [ "$NOAR" != "$ALVO" ]; }; then
  falha "a mudanca nao pegou. Rode ears_env confirmacao e ears_versao e me avise."
fi

echo
info "PRONTO. Confirmacao automatica LIGADA para todos os numeros."
echo "    Proximo D-1: hoje 10:30 se ainda for antes disso e for dia de semana, senao no proximo dia util as 10:30; na sexta tambem as 08:00 (horario de Brasilia)."
echo "    Proximo lembrete: 07:30 do proximo dia, para quem recebeu a confirmacao e nao respondeu."
echo "    Para acompanhar: ears_logs 5   |   Para parar: ears-confirmacao-desligar.sh"

