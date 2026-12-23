# Guia de testes: Fase 12, Agente no WSL

Roteiro manual para fechar a Fase 12. Cobre os critérios de pronto do [spec](../specs/fase-12-agente-wsl.md) que os testes automatizados não alcançam.

## Convenções

- Comandos de **PowerShell** num terminal comum; os de **WSL**, dentro da distro.
- Com o Go instalado (`winget install GoLang.Go`), rode `dotnet run --project src/Severino.App`, depois de sair do Severino instalado pela bandeja.
- Um servidor na porta 3000 do **Windows** faz o papel do app:

  ```powershell
  npx --yes http-server -p 3000 -a 127.0.0.1
  ```

- No Severino: a rota `meuapp.sev → 127.0.0.1:3000` com HTTPS, e o serviço `pedidos.loja` com a porta `80 → 127.0.0.1:3000` marcada como HTTP.

Faça as partes 1 a 3 em modo NAT e repita a parte 1 em modo espelhado. O modo fica em `%UserProfile%\.wslconfig` (`networkingMode=nat` ou `mirrored`) e muda depois de `wsl --shutdown`.

## Parte 1. Chamar de dentro do WSL

1. **Ligar.** Em Configurações › WSL, ligue a distro, com ela rodando.
   - Esperado: "Iniciando o agente…" e, em segundos, "2 nomes, pelo agente …".
2. **Chamar.** No WSL:

   ```bash
   curl -sIL http://meuapp.sev | grep HTTP
   curl -sI http://pedidos.loja | head -1
   ```

   - Esperado: os dois respondem. Com a CA fora da distro, o primeiro para no 307; ligue **Confiar na CA local nas distros** e repita.
3. **Ver.** Abra Requisições.
   - Esperado: as linhas têm o selo **WSL**, e os detalhes dizem "Veio de: WSL (sua distro)". Uma chamada feita no Windows não tem o selo.
4. **Regras e senha.** Ponha um cabeçalho de resposta em `pedidos.loja` e Basic Auth em `meuapp.sev`.
   - Esperado: no WSL, o cabeçalho aparece no `curl -i`, e a rota responde 401 sem a senha.
5. **Curinga.** Crie a rota `*.loja.sev`.
   - Esperado: a linha da distro diz que ela ficou de fora, e por quê.

## Parte 2. Ciclo de vida

1. **Pausar e retomar** pela bandeja.
   - Esperado: pausado, `grep Severino /etc/hosts` não mostra nada e a tela diz "Pausada com o Severino."; retomado, os nomes voltam.
2. **Matar.** Encerre `Severino.exe` pelo Gerenciador de Tarefas.
   - Esperado: em segundos o bloco some do `/etc/hosts`, e `pgrep severino-agent` não acha nada.
3. **Desligar o WSL.** Com o Severino aberto, `wsl --shutdown`. Espere 30 s e rode `wsl --list --running`.
   - Esperado: nenhuma distro rodando. Abra a distro: os nomes voltam em até 10 s.

## Parte 3. Convivência e remoção

1. **Banco na distro.** Com o serviço `banco.loja` na porta 5432 e o Severino aberto, suba no WSL `docker run --rm -p 5432:5432 -e POSTGRES_PASSWORD=x postgres`.
   - Esperado em NAT: o container sobe. Na rede espelhada ele é recusado, porque o Windows já usa a porta; veja os limites do spec.
2. **Desligar a distro** em Configurações › WSL.
   - Esperado: `/opt/severino` e o bloco do `/etc/hosts` somem.
3. **Atualizar de uma versão antiga.** Com o Severino 0.7.1 aberto e a distro ligada, encerre-o à força e abra este.
   - Esperado: `sudo iptables -t nat -S` não tem mais `SEVERINO` nem `SEVERINO-POST`, só a cadeia com sufixo.
