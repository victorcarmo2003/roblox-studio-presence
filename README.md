# roblox-studio-presence

Discord Rich Presence para o **Roblox Studio no Windows**: mostra no Discord que você está
no Studio, o place aberto, o tempo nele e o ícone do jogo publicado. Tem um modo
**privacy** controlado pelo terminal. É o port pro Windows do `studio-presence` do
[roblox-linux](https://github.com/victorcarmo2003/roblox-linux).

## Instalar

No PowerShell:

```powershell
irm https://raw.githubusercontent.com/victorcarmo2003/roblox-studio-presence/main/install.ps1 | iex
```

O instalador:
- não baixa binários: compila o código com o compilador C# que já vem no Windows (.NET Framework 4);
- instala em `%USERPROFILE%\.config\roblox-studio` e põe essa pasta no PATH;
- pergunta se o vigia deve abrir junto com o Windows (sem janela de console);
- liga o vigia.

Sem perguntar: troque `| iex` por

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/victorcarmo2003/roblox-studio-presence/main/install.ps1))) -Autostart
```

(ou `-NoAutostart`). Para remover, a mesma linha com `-Uninstall`.

Rodar de novo atualiza para a versão mais nova.

## Uso

```text
roblox-studio presence on|off|status    liga/desliga o Rich Presence (vale na hora)
roblox-studio privacy on|off            on: só "Roblox Studio" e o tempo; off: place e ícone também
roblox-studio privacy hide <placeId>    esse place sempre aparece como privacy on
roblox-studio privacy show <placeId>    tira o place da lista
roblox-studio start|stop                liga/desliga o vigia em segundo plano
roblox-studio status                    estado e o que está no Discord agora
roblox-studio autostart on|off          abrir o vigia junto com o Windows
```

O vigia relê a configuração a cada 5 s, então `privacy on` vale com o Studio aberto.

Com algum place escondido (`privacy hide`), um place de placeId desconhecido (arquivo local,
não publicado) também aparece como privacy on.

## Como funciona

- Acha a janela `<place> - Roblox Studio` do `RobloxStudioBeta.exe`.
- Lê o placeId no log do processo do Studio dono da janela
  (`%LOCALAPPDATA%\Roblox\logs\*Studio*_last.log`) e busca o ícone do jogo na API de thumbnails
  do Roblox. Places locais não têm ícone.
- Fala com o Discord pelo pipe `\\.\pipe\discord-ipc-N`. Quando o Studio fecha, limpa o status.

## Configuração

`%USERPROFILE%\.config\roblox-studio\studio-presence.conf`, linhas `chave=valor`, todas opcionais:

```text
client_id=<Application ID de um app seu no Discord>
large_image=<chave do asset no app, ou uma URL https>
enabled=yes|no
privacy=on|off
private_places=<placeIds separados por vírgula>
```

Sem `client_id` usa o app "ROBLOX" do próprio Discord: aparece "Jogando ROBLOX", com
"Roblox Studio" na primeira linha e o place na segunda. Para aparecer "Jogando Roblox Studio",
crie um app com esse nome em <https://discord.com/developers/applications> e ponha o ID
em `client_id`. O Studio não está na base de jogos do Discord, então não conta para missões.

## Licença

LGPL-2.1-or-later, como o roblox-linux.
