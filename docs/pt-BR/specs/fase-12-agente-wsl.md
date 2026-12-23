# Spec: Fase 12, Agente no WSL

Status: pedida e implementada em 2026-12-23; falta o roteiro manual do [guia de testes](../testes/fase-12-agente-wsl.md) e a prova em modo NAT.

## Objetivo

Um app dentro do WSL chama `meuapp.sev` ou `pedidos.loja`, e a chamada passa pelo Severino no Windows. Com isso ela ganha o mesmo que uma chamada do Windows: regras, HTTPS, senha e uma linha em Requisições.

Até a Fase 11, a distro ia direto ao destino por regras de `iptables` (ver [Fase 4](fase-4-servicos.md)). O Severino não via essas chamadas, os apps do Windows ficavam fora de alcance e as rotas web só existiam com a rede espelhada.

## Como funciona

```text
app na distro → pedidos.loja:80 → agente na distro → túnel pelo wsl.exe → Severino → 127.77.0.5:80 no Windows
```

- **O agente só escuta e repassa bytes.** Fica em `agent/`, em Go, um binário de cerca de 3,5 MB sem dependências, para x64 e ARM64.
- **O túnel é a entrada e a saída padrão do `wsl.exe`.** Não há porta aberta em placa de rede, regra de firewall nem administrador. Funciona igual em qualquer modo de rede.
- **No Windows, a conexão entra pela mesma porta de sempre.** Daí em diante não há código específico para o WSL.
- **Endereços:** os serviços usam o mesmo `127.77.x.y` do Windows. As rotas usam `127.77.0.1`, nas portas do proxy, então a URL é a mesma dos dois lados.
- **A distro só alcança o que o Severino publica.** O agente informa o endereço que o app chamou, e o Windows decide para onde vai. Qualquer outro é recusado.

### Por que sobrou uma regra de `iptables`

O plano era tirar o `iptables`. A prova mostrou que não dá: no Linux, quem escuta em `127.77.0.5:5432` impede qualquer programa de abrir `0.0.0.0:5432`. O agente derrubaria o Postgres do Docker da própria distro.

Por isso ele escuta numa porta alta de `127.0.0.1`, e uma regra local traz a porta certa até ela. É uma cadeia só do Severino, ligada a `OUTPUT`. O `route_localnet` e o `MASQUERADE` saíram.

Sem `iptables` na distro, o agente escuta direto nos endereços, e Configurações › WSL avisa desse efeito.

### Ciclo de vida

- **Instalar:** o Severino copia o binário para `/opt/severino/severino-agent`, como root, e confere o SHA-256. Troca quando a versão muda.
- **Iniciar:** só numa distro escolhida que já esteja rodando. Depois que o agente encerra, o Severino espera 5 s antes de tentar de novo, para não desfazer um `wsl --shutdown`.
- **Encerrar:** pausar, sair ou matar o Severino fecha o túnel. O agente então tira os nomes do `/etc/hosts`, a cadeia do `iptables` e sai.
- **Falha:** depois de três encerramentos seguidos com menos de 30 s, o Severino para de tentar e mostra o motivo. "Aplicar de novo" ou reiniciar a distro recomeça.
- **Remover:** desligar a distro em Configurações, "Limpar tudo" e o `--cleanup` apagam também o binário. As distros que receberam o agente ficam em `State.WslAgentDistros`.
- **Conferência:** a cada 15 s o agente repõe o bloco ou as regras que outro programa tirou.

### O arquivo hosts da distro

O bloco vai no **começo** do arquivo. O WSL pode copiar para lá as linhas do hosts do Windows, com `127.0.0.1`, que na distro é ela mesma; a primeira linha vence. Um nome só entra quando algo responde por ele.

### Protocolo

Depois de uma marca de início, quadros nos dois sentidos: tipo (1 byte), conexão (4), tamanho (4) e conteúdo. Os tipos estão em `agent/tunnel.go` e `WslTunnel.cs`. Cada conexão tem uma janela de 1 MB por sentido, então uma lenta não segura as outras.

## Critérios de pronto

1. Na distro, `curl http://meuapp.sev` e `curl http://pedidos.loja` chegam a apps do Windows e aparecem em Requisições com o selo **WSL** e o nome da distro.
2. HTTPS, regras e senha valem igual nos dois lados.
3. `wsl --shutdown` não é desfeito, e os nomes voltam quando a distro volta.
4. Configurações › WSL mostra, por distro, a versão do agente, quantos nomes estão ativos e o que ficou de fora, com o motivo.
5. Pausar, sair e matar o Severino deixam o `/etc/hosts` e o `iptables` como estavam.

## O que já foi medido

Em Ubuntu 26.04 com rede espelhada, com o proxy, os serviços e o agente reais, fora da janela do app:

| Medida | Resultado |
|---|---|
| Ida e volta numa conexão TCP aberta | 0,8 ms na mediana, 1,3 ms no p95 |
| 300 conexões TCP, 100 ao mesmo tempo | 300 responderam com o conteúdo intacto |
| Baixar 200 MB | cerca de 85 MB/s |
| Enviar 100 MB | cerca de 64 MB/s |
| Nomes de volta depois de religar a distro | menos de 1 s nesse teste; até 10 s pela consulta |
| `/etc/hosts` depois de pausar, matar e remover | idêntico ao original |

## Limites conhecidos

- **Modo NAT não testado.** O túnel não usa a rede, então deve valer igual.
- **A distro não desliga por inatividade** enquanto o agente roda.
- **Curinga** (`*.sev`) fica de fora: o arquivo hosts não aceita.
- **WSL 1** não é atendido, e a tela diz como converter.
- **Porta disputada na rede espelhada.** Windows e distro dividem as portas. Se a distro já usa `0.0.0.0:5432`, o Windows não consegue abrir a 5432 do serviço, e o contrário também vale. É do WSL, com ou sem agente. No primeiro caso, os apps da distro continuam chegando ao serviço, por uma porta interna do túnel.
- **Container da distro chamado pela própria distro** faz WSL → Windows → WSL.
- **Containers como origem das chamadas** continuam fora, como decidido em 2026-10-10.

## Decisões

- **Go, e não C# com Native AOT.** Compila para Linux direto do Windows, aqui e no Release. O custo é uma segunda linguagem para poucas centenas de linhas.
- **Sem serviço do systemd.** Fora do Severino, o agente não teria com quem falar.
- **Um agente por distro.** As distros do WSL 2 podem dividir a rede, então cada uma tem a sua cadeia. Sem `iptables`, a primeira segura os endereços e atende as outras.
- **Sem Go, o app compila sem o agente** na máquina de quem desenvolve, e a tela avisa. No CI e no `build-installer.ps1` o Go é obrigatório (`RequireWslAgent`): o build do app compila o agente antes, com a mesma versão, e falha se não conseguir. Um teste confere que os dois lados usam o mesmo protocolo.
