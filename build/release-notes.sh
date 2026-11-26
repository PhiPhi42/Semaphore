#!/usr/bin/env bash
# =============================================================================
# Notes de version de Sémaphore, écrites sur la sortie standard.
#
# Usage : build/release-notes.sh <version> [fichier-changelog]
#
#   1. Si le journal des changements (CHANGELOG.md par défaut) contient une
#      section « ## [<version>] », son contenu est repris jusqu'à la section
#      suivante (« ## … »), sans la ligne de titre.
#   2. Sinon, repli sur les messages de commit depuis la dernière étiquette
#      (git describe --tags --abbrev=0) ; sans étiquette, tout l'historique.
#      En CI, il faut GIT_DEPTH: 0 pour que les étiquettes soient présentes.
#
# Testable en local : build/release-notes.sh 0.6.2 /chemin/vers/CHANGELOG.md
# =============================================================================
set -euo pipefail

if [ "$#" -lt 1 ] || [ -z "$1" ]; then
  echo "Usage : $0 <version> [fichier-changelog]" >&2
  exit 2
fi

version="$1"
changelog="${2:-CHANGELOG.md}"

# Section du journal des changements : de « ## [version] » à la section suivante.
# L'en-tête est comparé comme une chaîne (pas d'expression régulière) pour que
# les points de « 0.6.2 » ne soient pas interprétés.
extraire_section() {
  awk -v entete="## [${version}]" '
    index($0, entete) == 1 { dans = 1; next }
    dans && /^## / { exit }
    dans { print }
  ' "$changelog"
}

# Retire les lignes vides de début et de fin.
rogner() {
  awk '
    NF { for (i = 0; i < vides; i++) print ""; vides = 0; imprime = 1; print; next }
    imprime { vides++ }
  '
}

notes=""
if [ -f "$changelog" ]; then
  notes="$(extraire_section | rogner)"
fi

if [ -n "${notes//[[:space:]]/}" ]; then
  printf '%s\n' "$notes"
  exit 0
fi

# Repli : messages de commit depuis la dernière étiquette.
echo "Section [${version}] absente ou vide dans ${changelog} : repli sur les commits." >&2
if derniere="$(git describe --tags --abbrev=0 2>/dev/null)"; then
  plage="${derniere}..HEAD"
  echo "Dernière étiquette : ${derniere}." >&2
else
  plage="HEAD"
  echo "Aucune étiquette : tout l'historique est repris." >&2
fi

commits="$(git log --no-merges --pretty='format:- %s' "$plage")"
if [ -z "$commits" ]; then
  commits="- Aucun changement depuis la version précédente."
fi
printf '%s\n' "$commits"
