# Fase 14: Respostas com o endereço da rota

Um app em `http://localhost:3000` só conhece esse endereço. Atrás do Severino ele redireciona o login para `localhost:3000`, e o navegador sai da rota; ou manda um cookie de `localhost`, e o navegador recusa. Aqui as respostas passam a combinar com o nome que o cliente chamou.

**Estado:** implementada; falta o [guia manual](../testes/fase-14-respostas.md).

## O que muda na volta

Vale para rotas e para portas de serviço marcadas como HTTP, sem opção para ligar. O código fica em `PublicAddresses.cs` (as contas) e `AnswerTransform.cs` (a aplicação).

| Cabeçalho | O app envia | O navegador recebe |
|---|---|---|
| `Location` | `http://localhost:3000/login` | `https://meuapp.sev/login` |
| `Location`, na rota `/api` que retira o caminho | `/login` | `/api/login` |
| `Set-Cookie` | `s=1; Domain=localhost` | `s=1` |
| `Set-Cookie`, na rota `/api` que retira o caminho | `s=1; Path=/app` | `s=1; Path=/api/app` |
| `Strict-Transport-Security` | qualquer valor | nada |

### Redirecionamentos

- **Só muda o endereço do próprio destino:** o da rota, o Host que ela envia e os equivalentes `localhost`, `127.0.0.1`, `[::1]` e `0.0.0.0` na mesma porta. Outro app, outra porta ou outro site ficam como vieram.
- **HTTPS que o app não vê.** Se ele recebe o nome certo mas responde `http://` a uma chamada HTTPS, vira `https://`.
- **Quem cita o domínio da rota sabe o que faz.** Uma API em `/api` que manda para `http://meuapp.sev/` quer a página inicial: o caminho não entra.
- **Quem já põe o prefixo não ganha outro.** O app recebe `X-Forwarded-Prefix` com o caminho retirado.
- **Sem laço.** Um app que insiste em outro esquema mandaria o navegador de volta ao mesmo endereço para sempre. Nesse caso a resposta passa como veio.

### Cookies

- **`Domain` que não cobre o nome chamado sai.** O navegador recusaria o cookie de qualquer jeito; sem `Domain`, ele é do nome chamado.
- **`Path=/` não muda.** Páginas fora da rota podem ler esse cookie, como o `XSRF-TOKEN`.

### HSTS

Sai sempre. O navegador guarda por meses e continuaria forçando HTTPS depois de a pessoa desligá-lo. É a mesma decisão do 307 no [planejamento](../planejamento.md).

As regras de cabeçalho da rota rodam depois e têm a última palavra, inclusive para enviar HSTS. Agora também valem para `X-Forwarded-*`, que o YARP sobrescrevia.

## Host enviado ao destino

Em Avançado, no lugar da caixa "Preservar o Host original":

| Opção | Para quê |
|---|---|
| O do destino (padrão) | Vite, webpack e a maioria |
| O original | apps que geram URLs absolutas ou conferem a origem do formulário |
| Outro (`hostHeader`) | Ingress e servidores que escolhem o site pelo nome |

Com destino HTTPS, o certificado também é pedido com esse nome (SNI). `hostHeader` vence `preserveHost` e vai nos backups e arquivos de projeto. Uma versão anterior do Severino ignora o campo.

## Ver o que mudou

Nos detalhes da requisição, em Cabeçalhos, **Volta** é o que o navegador recebeu. Logo abaixo aparecem os cabeçalhos alterados, como o app enviou.

## Fora desta fase

- **Endereços dentro do conteúdo.** Links em HTML ou JSON não são reescritos: exigiria descomprimir e alterar cada resposta. O caminho é o Host original ou o `X-Forwarded-*`.
- **Endereços dentro de parâmetros**, como o `redirect_uri` do OAuth: quem confere é o servidor de login.
- **Redirecionamento para outro app que também tem rota**, como a API que volta para `localhost:3000`. O endereço funciona; só não tem o nome.
- **Cookie `Secure` numa rota sem HTTPS.** O navegador recusa; a saída é ligar o HTTPS da rota.

## Conferido

Em 2026-12-23, com o Edge e um app ASP.NET Core com login por cookie de `localhost`:

| Rota | 0.8.0 terminava em | Agora termina em |
|---|---|---|
| `https://meuapp.sev` | `http://localhost:3000/privado` | `https://meuapp.sev/privado` |
| `http://painel.sev/api`, retirando o caminho | `http://localhost:3000/privado` | `http://painel.sev/api/privado` |
| `https://api.sev`, com Host próprio | não existia | `https://api.sev/privado` |

Não foi conferido com um Ingress real.
