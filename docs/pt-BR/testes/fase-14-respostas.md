# Fase 14: guia de teste

Confere a [Fase 14](../specs/fase-14-respostas.md) com um app seu que tenha login. Leva uns 10 minutos.

## 1. Login

1. Crie uma rota com HTTPS para o app, como `meuapp.sev`, e entre pelo navegador.
   - O endereço continua em `https://meuapp.sev` depois do login.
   - Recarregar a página mantém a sessão.
2. Em **Requisições**, abra a chamada do login e vá em **Cabeçalhos**.
   - Se o app usou o próprio endereço, há uma seção com o que ele enviou, e **Volta** mostra o endereço da rota.

## 2. Rota com caminho

1. Crie `meuapp.sev/api` para uma API, com a opção de retirar o caminho, e chame um endereço dela que redirecione.
   - O navegador vai para `meuapp.sev/api/…`, e não para `meuapp.sev/…`.

## 3. Host enviado ao destino

1. Edite a rota e abra **Avançado**. Uma rota que preservava o Host aparece com **O original** marcado.
2. Marque **Outro** e salve com o campo vazio, depois com `http://x`: os dois mostram erro.
3. Informe um nome que o servidor conheça e salve. O app responde pelo site desse nome.
4. Exporte e importe um backup: o Host continua lá.

## 4. Ingress (se tiver um)

1. Aponte uma rota para o IP do controlador, com o Host do Ingress em **Outro**.
   - O app abre pelo nome da rota, e os redirecionamentos não saem dela.
