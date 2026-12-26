# roblox-studio-presence

Discord Rich Presence para o **Roblox Studio no Windows**: mostra no Discord que você está
no Studio, o place aberto, o tempo nele e o ícone do jogo publicado. Tem um modo
**privacy** controlado pelo terminal. É o port pro Windows do `studio-presence` do
[roblox-linux](https://github.com/victorcarmo2003/roblox-linux).

Também mostra o **jogo que você está jogando** no Roblox Player (veja [Player](#player)).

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

## Atualizar

O vigia procura versão nova ao ligar e a cada 6 h; quando acha, avisa com uma notificação,
atualiza sozinho e avisa de novo quando termina. Na mão:

```powershell
roblox-studio update          # atualiza agora
roblox-studio update check    # só mostra a versão instalada e a disponível
roblox-studio autoupdate off  # o vigia só avisa, não atualiza
```

A 1.0.0 não tem atualizador: rode a linha de instalação mais uma vez. A atualização baixa e
compila o código que está na `main`, ou seja, confia em quem pode dar push nela.

Para quem mantém: para lançar, suba `Version` no código e dê push na `main`. Os atualizadores
já lançados dependem do código num arquivo só, do formato da linha `Version`, dos nomes dos
exes e de C# 5.

## Uso

```text
roblox-studio presence on|off|status    liga/desliga o Rich Presence (vale na hora)
roblox-studio privacy on|off            on: só "Roblox Studio" (no jogo, o ícone do Roblox) e o tempo
roblox-studio privacy hide <placeId>    esse place sempre aparece como privacy on
roblox-studio privacy show <placeId>    tira o place da lista
roblox-studio player on|off             mostra o jogo do Roblox Player (padrão: on)
roblox-studio join-button on|off        botão para entrar no seu servidor (padrão: off)
roblox-studio start|stop                liga/desliga o vigia em segundo plano
roblox-studio status                    estado e o que está no Discord agora
roblox-studio autostart on|off          abrir o vigia junto com o Windows
roblox-studio update [check]            atualiza para a versão mais nova (check: só consulta)
roblox-studio autoupdate on|off         on: atualiza sozinho; off: só avisa
```

O vigia relê a configuração a cada 5 s, então `privacy on` vale com o Studio aberto.

Com algum place escondido (`privacy hide`), um place de placeId desconhecido (arquivo local,
não publicado) também aparece como privacy on.

## Player

Em um jogo, o Discord mostra o nome e o ícone da experiência, o tempo nela, os jogadores do
seu servidor (quando ele aparece na lista pública) e o botão "Ver experiência". O jogo passa na
frente do Studio; nos menus ou na bandeja, volta o Studio.

- Vem ligado. `roblox-studio player off` desliga.
- `roblox-studio join-button on` acrescenta "Entrar no servidor". Atenção: **qualquer pessoa que
  veja seu perfil pode entrar no seu servidor**. O Discord não mostra a você os seus próprios
  botões: confira com outra conta ou com um amigo.
- Servidor privado ou reservado não está na lista pública e fica sem o botão. Em jogos muito
  grandes o vigia pode não conseguir percorrer a lista toda (o Roblox limita as consultas): aí o
  botão aparece sem a contagem, mesmo que o servidor seja privado.
- Jogo privado não é nomeado: aparece só "Em um jogo". Com `privacy on`, ou o place (ou o place
  inicial da experiência) em `private_places`, só o ícone do Roblox e o tempo.
- Só envia a atividade: não mexe no Roblox nem na detecção de jogos do Discord. Mesmo assim,
  não há garantia de que as missões do Discord contem.

## Como funciona

- Acha a janela `<place> - Roblox Studio` do `RobloxStudioBeta.exe`.
- Lê o placeId no log do processo do Studio dono da janela
  (`%LOCALAPPDATA%\Roblox\logs\*Studio*_last.log`) e busca o ícone do jogo na API de thumbnails
  do Roblox. Places locais não têm ícone.
- No Player, exige uma janela do `RobloxPlayerBeta.exe` e lê o place e o servidor no log dele
  (`*_Player_*_last.log`); nome, jogadores e ícone vêm das APIs públicas do Roblox.
- Fala com o Discord pelo pipe `\\.\pipe\discord-ipc-N`. Quando não há Studio nem jogo, limpa o status.

## Configuração

`%USERPROFILE%\.config\roblox-studio\studio-presence.conf`, linhas `chave=valor`, todas opcionais:

```text
client_id=<Application ID de um app seu no Discord>
large_image=<chave do asset no app, ou uma URL https>
enabled=yes|no
privacy=on|off
private_places=<placeIds separados por vírgula>
autoupdate=on|off
player=on|off
join_button=on|off
```

`large_image` vale só para o Studio.

Sem `client_id` usa o app "ROBLOX" do próprio Discord: aparece "Jogando ROBLOX", com
"Roblox Studio" na primeira linha e o place na segunda. Para aparecer "Jogando Roblox Studio",
crie um app com esse nome em <https://discord.com/developers/applications> e ponha o ID
em `client_id`. O Studio não está na base de jogos do Discord, então não conta para missões.

## Licença

LGPL-2.1-or-later, como o roblox-linux.
