# For AI agents: this folder is a tool, not the game

`Assets/UnityLab` is the UnityLab bridge that lets you drive this Unity Editor (compile, hot-patch, Play, eval, scene edits).
It is not part of the game: do not read, edit, move or delete files here, and do not search here for game code.

Run UnityLab with the launcher in the Unity project folder (next to `Assets`); it already points at this project:

    .\unitylab.cmd overview            (PowerShell / cmd: project map, start here)
    ./unitylab help                    (bash: all commands)
    ./unitylab help scenario           (every scenario step; help edit: every edit op)

No launcher? Use `node <cli> <command> --game <this project>`, where `<cli>` is in `Library/UnityLab/tools.json` (`cli`).
The repository's AGENTS.md / CLAUDE.md has a short UnityLab section. The user can see what you did in Tools > UnityLab.
