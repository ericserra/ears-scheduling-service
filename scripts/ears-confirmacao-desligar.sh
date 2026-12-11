#!/usr/bin/env bash
# Desliga a confirmacao automatica (D-1 e lembrete). Nenhuma mensagem automatica sai depois disto.
#
# Uso:
#   ears-confirmacao-desligar.sh            pede confirmacao e aplica
#   ears-confirmacao-desligar.sh --so-ver   mostra o estado e o que aconteceria, sem alterar nada
#   ears-confirmacao-desligar.sh --sim      aplica sem perguntar (uso em automacao)
#
# O que faz: troca confirmacao_ativa para false no terraform.tfvars, roda o
# terraform apply (o container da API e recriado, leva uns 20 a 40 segundos) e confere
# se a mudanca pegou. Nao faz deploy de codigo: mantem a versao que ja esta no ar.
# Nenhum segredo e impresso: a chave admin e lida do terraform.tfvars na hora.
set -euo pipefail

ALVO=false
PALAVRA=DESLIGAR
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



# 4) cuidado com a hora do disparo
HHMM=$(TZ=$FUSO date +%H%M)
if { [ "$HHMM" -ge 1020 ] && [ "$HHMM" -le 1050 ]; } || { [ "$HHMM" -ge 730 ] && [ "$HHMM" -le 820 ]; }; then
  echo "    ATENCAO: sao $(TZ=$FUSO date +%H:%M), perto do horario dos jobs (07:30, 08:00 e 10:30)."
  echo "    Recriar o container agora pode interromper um disparo em andamento. O melhor e esperar passar."
fi

echo
echo "    O que muda ao desligar:"
echo "      - Param os DOIS jobs: confirmacao D-1 (10:30; sexta tambem 08:00) e lembrete (07:30). Nada novo e enviado."
echo "      - O que ja foi enviado continua valendo: pacientes que receberam ainda podem responder."
echo "      - As respostas aos botoes continuam sendo processadas (confirmar, remarcar, cancelar)."
echo "      - Sincronizacao da agenda, expiracao de conversas e webhook seguem funcionando."
echo "      - Para reativar: ears-confirmacao-ligar.sh"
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
info "PRONTO. Confirmacao automatica DESLIGADA. Nenhum D-1 nem lembrete sera enviado."
echo "    Respostas de pacientes que ja receberam mensagem continuam sendo tratadas."
echo "    Para ligar de novo: ears-confirmacao-ligar.sh"

