#!/usr/bin/env bash
# Altivy Pocket Relay: instalacao rapida (docs/instalacao.md).
#
# Baixa o pacote Native AOT da release, confere o SHA-256 do SHA256SUMS e, com o gh autenticado,
# a atestacao de proveniencia do GitHub; extrai numa pasta temporaria e abre o assistente
# (Altivy.PocketRelay.Host setup), que instala em ~/.local/lib/pocketrelay e configura o servico.
# Sem sudo. Argumentos depois das opcoes vao para o setup (ex.: --answers <arquivo>).
#
#   curl -fsSLO https://github.com/altivy-it/PocketRelay/releases/latest/download/install.sh
#   curl -fsSLO https://github.com/altivy-it/PocketRelay/releases/latest/download/SHA256SUMS
#   sha256sum --check --ignore-missing SHA256SUMS && bash install.sh
set -euo pipefail

readonly REPOSITORY="altivy-it/PocketRelay"
# Substituido pela versao da release ao publicar; no repositorio, vale a ultima estavel.
readonly RELEASE_VERSION="__POCKETRELAY_VERSION__"

usage() {
  cat <<'EOF'
Uso: bash install.sh [--version X.Y.Z] [--no-attestation] [--] [argumentos do setup]

  --version X.Y.Z    Versao a instalar (padrao: a desta release; fora dela, a ultima estavel)
  --no-attestation   Nao verifica a atestacao com o gh (o SHA-256 e sempre conferido)
  --help             Mostra esta ajuda

Depois de --, os argumentos vao para o assistente, por exemplo: -- --answers respostas.env
EOF
}

fail() {
  printf 'Erro: %s\n' "$1" >&2
  exit 1
}

version=""
attestation=true
while [[ $# -gt 0 ]]; do
  case "$1" in
    --version)
      [[ $# -ge 2 ]] || fail "--version exige um valor."
      version="${2#v}"
      shift 2
      ;;
    --no-attestation)
      attestation=false
      shift
      ;;
    --help | -h)
      usage
      exit 0
      ;;
    --)
      shift
      break
      ;;
    *)
      break
      ;;
  esac
done

[[ "$(id -u)" -ne 0 ]] || fail "rode como o seu usuario, sem sudo: o Relay e um servico de usuario."
[[ "$(uname -s)" == "Linux" ]] || fail "o Pocket Relay roda em Linux."

case "$(uname -m)" in
  x86_64 | amd64) rid="linux-x64" ;;
  aarch64 | arm64) rid="linux-arm64" ;;
  *) fail "arquitetura $(uname -m) sem pacote (linux-x64 ou linux-arm64)." ;;
esac

if [[ -z "$version" && "$RELEASE_VERSION" != __* ]]; then
  version="$RELEASE_VERSION"
fi

if [[ -n "$version" ]]; then
  [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$ ]] || fail "versao invalida: $version."
  base="https://github.com/${REPOSITORY}/releases/download/v${version}"
else
  base="https://github.com/${REPOSITORY}/releases/latest/download"
fi

for tool in tar sha256sum; do
  command -v "$tool" >/dev/null 2>&1 || fail "$tool nao encontrado."
done

download() {
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL --proto '=https' --tlsv1.2 -o "$2" "$1"
  elif command -v wget >/dev/null 2>&1; then
    wget -q --https-only -O "$2" "$1"
  else
    fail "curl ou wget e necessario para baixar a release."
  fi
}

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
chmod 700 "$work"

asset="pocket-relay-${rid}.tar.gz"
printf 'Baixando %s (%s)...\n' "$asset" "${version:-ultima estavel}"
download "${base}/${asset}" "${work}/${asset}" || fail "nao foi possivel baixar ${base}/${asset}."
download "${base}/SHA256SUMS" "${work}/SHA256SUMS" || fail "nao foi possivel baixar ${base}/SHA256SUMS."

expected="$(awk -v name="$asset" '$2 == name || $2 == "*" name { print $1 }' "${work}/SHA256SUMS")"
[[ "$expected" =~ ^[0-9a-f]{64}$ ]] || fail "$asset nao consta no SHA256SUMS."
(cd "$work" && printf '%s  %s\n' "$expected" "$asset" | sha256sum --check --status) \
  || fail "o SHA-256 de $asset nao confere com o SHA256SUMS: download alterado ou corrompido."
printf 'SHA-256 conferido.\n'

if [[ "$attestation" == true ]] && command -v gh >/dev/null 2>&1 && gh auth status >/dev/null 2>&1; then
  gh attestation verify "${work}/${asset}" -R "$REPOSITORY" >/dev/null \
    || fail "a atestacao de proveniencia de $asset nao foi verificada pelo gh."
  printf 'Atestacao de proveniencia do GitHub conferida.\n'
elif [[ "$attestation" == true ]]; then
  printf 'Atestacao nao verificada (gh ausente ou sem login): gh attestation verify %s -R %s\n' "$asset" "$REPOSITORY"
fi

mkdir "${work}/pacote"
tar -xzf "${work}/${asset}" -C "${work}/pacote"
[[ -x "${work}/pacote/Altivy.PocketRelay.Host" ]] || fail "pacote sem Altivy.PocketRelay.Host."

# Sem exec: o trap remove a pasta temporaria depois do setup (que copia o pacote para ~/.local/lib).
"${work}/pacote/Altivy.PocketRelay.Host" setup "$@"
