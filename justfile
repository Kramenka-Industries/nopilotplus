export NUCLEAR_OPTION_GAME := env_var_or_default("NUCLEAR_OPTION_GAME", home_directory() + "/.steam/debian-installation/steamapps/common/Nuclear Option")

default: build

# Compile against the assemblies in the selected game installation.
build:
    #!/usr/bin/env bash
    set -euo pipefail

    DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-/tmp/nopilotplus-dotnet}" dotnet build NoPilotPlus.csproj -v:minimal

# Build and copy the plugin into the selected game's BepInEx folder.
install: build
    #!/usr/bin/env bash
    set -euo pipefail

    plugin_dir="$NUCLEAR_OPTION_GAME/BepInEx/plugins"
    if [[ ! -d "$plugin_dir" ]]; then
      printf 'Missing BepInEx plugins directory: %s\n' "$plugin_dir" >&2
      exit 1
    fi
    if pgrep -f NuclearOption >/dev/null 2>&1; then
      echo "Nuclear Option is running; not installing (the game maps the DLLs). Quit the game and retry." >&2
      exit 1
    fi

    install -m 644 bin/NoPilotPlus.dll "$plugin_dir/NoPilotPlus.dll"
    printf '%s\n' "$plugin_dir/NoPilotPlus.dll"

# Inspect game assembly types, fields, method signatures, and optional IL.
inspect type method="":
    #!/usr/bin/env bash
    set -euo pipefail

    DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-/tmp/nopilotplus-dotnet}" dotnet run --project tools/AssemblyInspector/AssemblyInspector.csproj -p:GameDir="$NUCLEAR_OPTION_GAME" -- "$NUCLEAR_OPTION_GAME/NuclearOption_Data/Managed/Assembly-CSharp.dll" "{{type}}" "{{method}}"

# Run the flight-test survey: launches the game into Free Flight and measures every installed airframe.
survey only="":
    #!/usr/bin/env bash
    set -euo pipefail

    args=(-autoHost -mission "Free Flight" -socket Offline -state SinglePlayer -nppSurvey)
    if [[ -n "{{only}}" ]]; then
      args+=(-nppOnly "{{only}}")
    fi
    exec "$NUCLEAR_OPTION_GAME/NuclearOption.exe" "${args[@]}"
