# Guia de testes: Fase 13, Fontes de Kubernetes e Docker

Roteiro manual para fechar a Fase 13 ([spec](../specs/fase-13-fontes.md)). Use um cluster e um Docker de desenvolvimento, no Windows ou no WSL.

## Preparação

- Rode `dotnet run --project src/Severino.App`, depois de sair do Severino instalado pela bandeja.
- Dois projetos do Compose com um serviço `db` publicado em portas diferentes. Num deles, um `web` com duas réplicas.
- Um namespace `loja` com um service NodePort, um ClusterIP e, se puder, um Ingress.

## Parte 1. Importar

- [ ] Serviços › Importar lista Kubernetes e Docker agrupados; `kube-system` vem recolhido.
- [ ] Com mais de um contexto, a lista aparece ao lado de Kubernetes. Trocar mostra os serviços do outro, e `kubectl config current-context` continua igual.
- [ ] O mesmo com `docker context`, se houver outro.
- [ ] Um NodePort que não abre do Windows aparece por port-forward, com o motivo.
- [ ] Um container parado aparece como parado; o `web` aparece uma vez, com o aviso de réplicas.
- [ ] Marcar os dois `db`: o segundo entra como `db.projeto`.
- [ ] Desmarcar uma forma de nome muda os nomes nas linhas.
- [ ] Com a opção de HTTP, a porta 80 importada aparece com `http`, e a chamada em Requisições.
- [ ] Importar de novo: a janela abre com as mesmas escolhas, e o filtro separa os já importados.

## Parte 2. Acompanhar

- [ ] Criar um service em `loja`: em segundos, a aba Serviços sugere. **Adicionar** cria; **Dispensar** some e não volta; **Escolher** abre a janela com ele marcado.
- [ ] No menu da fonte, trocar para adicionar sozinho e subir um container novo no projeto: ele entra com um aviso.
- [ ] Parar um container: a linha diz que está parado. Remover: diz que não foi encontrado, e o menu oferece remover.
- [ ] Trocar o contexto atual com `kubectl config use-context`: as fontes continuam atualizando.
- [ ] Desligar o cluster: a fonte mostra o erro e se recupera quando ele volta.

## Parte 3. Ingress

- [ ] Um host sem TLS vira rota para `http://…:80`, e um com TLS para `https://…:443`.
- [ ] Um controlador que não responde do Windows aparece com o aviso.

## Parte 4. Quem já usava

- [ ] Com um `config.json` da 0.7.1 com serviços importados, abrir o app não sugere os serviços que já existiam.
