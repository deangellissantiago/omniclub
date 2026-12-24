# Deploy em produção — omniclub.run

VPS: `72.61.221.130` (Ubuntu 26.04, recriada do zero em 24/12/2026). Roda só
este projeto e o Clube do Tênis. Quem expõe 80/443 e renova os certificados
TLS é o Caddy (`caddy-proxy`), que tem pasta própria na VPS (`/opt/caddy`).
Os arquivos dele ficam versionados no repo do Clube do Tênis, em
`vps/caddy/`. O `DEPLOY.md` de lá também descreve como preparar uma VPS nova
(Docker, firewall, SSH só por chave, `sysstat`) e como recriá-la do zero.

Só o `frontend` deste projeto entra na rede `caddy_edge`, a rede do Caddy. O
backend fica inalcançável de fora: o nginx do container do frontend repassa
`/api/` para o serviço `backend` internamente (ver `frontend/nginx.conf`).

Em produção o backend se conecta direto no MongoDB Atlas via connection
string (`MONGODB_URI`, seção 4). O serviço `mongo` do `docker-compose.yml`
base existe só para o dev local. Na VPS ele nunca é iniciado: a seção 6 sobe
só `backend frontend`, explicitamente.

## 1. DNS

No provedor onde `omniclub.run` está registrado, crie os registros tipo
**A** apontando para o IP da VPS:

| Tipo | Nome | Valor |
|---|---|---|
| A | `@` (raiz) | `72.61.221.130` |
| A | `www` | `72.61.221.130` |

Confirme a propagação antes de seguir:
```bash
dig +short omniclub.run
dig +short www.omniclub.run
```
Ambos devem devolver `72.61.221.130`.

## 2. Preparar a pasta de deploy na VPS

As imagens (backend/frontend) são buildadas pelo GitHub Actions e publicadas
no GHCR. A VPS nunca precisa do código-fonte, só destes arquivos de compose.
Copie-os de novo sempre que mudarem:

```bash
ssh root@72.61.221.130 'mkdir -p /opt/omniclub'
scp docker-compose.yml docker-compose.prod.yml root@72.61.221.130:/opt/omniclub/
```

## 3. Caddy (no repo do Clube do Tênis)

O roteamento de `omniclub.run`/`www.omniclub.run` → `omniclub-frontend:80` é um
bloco do `vps/caddy/Caddyfile` do repo do Clube do Tênis. Para mudar algo:
1. Edite o arquivo lá.
2. Copie-o para `/opt/caddy` na VPS.
3. Recarregue o Caddy:

```bash
cd /opt/caddy && docker compose exec caddy caddy reload --config /etc/caddy/Caddyfile
```

A rede `caddy_edge` é criada uma única vez, na preparação da VPS
(`docker network create caddy_edge`). Sem ela, o `up -d` da seção 6 recusa
subir o `frontend`. O `Caddyfile` deste repo é só referência do bloco.

## 4. Configurar o `.env` de produção na VPS

`.env` não vai por git nem pelo workflow — crie
`/opt/omniclub/.env` manualmente na VPS com os mesmos segredos do seu `.env`
local, ajustando o que muda em produção:

```bash
JWT_SECRET=...
WELLHUB_BASE_URL=https://api.partners.gympass.com
WELLHUB_API_KEY=...
WELLHUB_WEBHOOK_SECRET=...
TOTALPASS_PARTNER_API_KEY=...   # chave de integrador do OmniClub no TotalPass
STRIPE_SECRET_KEY=...
STRIPE_WEBHOOK_SECRET=...
STRIPE_PRICE_AMOUNT_CENTS=9900
STRIPE_CURRENCY=brl

FRONTEND_URL=https://omniclub.run
MONGODB_URI=mongodb+srv://usuario:senha@cluster.mongodb.net/?retryWrites=true&w=majority

SEED_ADMIN_EMAIL=admin@seudominio.com
SEED_ADMIN_PASSWORD=escolha-uma-senha-forte-aqui
```

`FRONTEND_URL`, `MONGODB_URI`, `SEED_ADMIN_EMAIL` e `SEED_ADMIN_PASSWORD`
são obrigatórios no `docker-compose.prod.yml` — sem algum deles o
`docker compose up` recusa subir o `backend` pedindo a variável que falta
(`FRONTEND_URL` vira `Cors__AllowedOrigins__0`/`Billing__FrontendBaseUrl`;
`MONGODB_URI` vira `MongoDb__ConnectionString`; os dois últimos viram
`Seed__AdminEmail`/`Seed__AdminPassword` — ver seção 7).

`MONGODB_URI` é a connection string do cluster no MongoDB Atlas — o nome do
banco (`checkin_db`) não precisa estar na URI, quem define isso é
`MongoDb__DatabaseName` (já fixo em `checkin_db` no `docker-compose.yml`
base).

Note que `VITE_API_URL` **não** entra neste `.env`: diferente do
clubedotenis, o frontend deste projeto não tem substituição em runtime —
`VITE_API_URL` já vem inlinada na imagem publicada pelo CI (padrão relativo
`/api` — o nginx do container repassa ao backend, então funciona com e sem
`www` sem depender de CORS; ver `.github/workflows/build-images.yml`). Se
precisar mudar isso, é preciso rebuildar a imagem (variável de repositório
`VITE_API_URL` no GitHub, não `.env` da VPS).

## 5. Firewall

O UFW da VPS só libera 22, 80 e 443 (ver o DEPLOY.md do Clube do Tênis).
Nada novo a abrir para o Omniclub. Não publique nenhuma porta do
backend/frontend/mongo: as portas que o Docker publica passam por fora do
UFW, e o Caddy já alcança o frontend pela rede `caddy_edge`.

## 6. Subir (e atualizar depois)

O workflow só builda e publica as imagens no GHCR — não faz deploy sozinho.
Subir e atualizar a VPS é sempre manual, rodando isto lá:

```bash
cd /opt/omniclub
docker compose pull backend frontend
docker compose up -d backend frontend
```

Os dois arquivos de compose entram sozinhos pelo `COMPOSE_FILE` do `.env`
(`COMPOSE_FILE=docker-compose.yml:docker-compose.prod.yml`). Se ele não
estiver lá, passe `-f docker-compose.yml -f docker-compose.prod.yml`.

Liste `backend frontend` explicitamente (sem `mongo`) — o serviço `mongo` do
`docker-compose.yml` base é só para dev local; nesta VPS o banco é o Atlas
(`MONGODB_URI`), então ele nunca deve subir aqui.

`pull` só traz algo novo depois que existir pelo menos um push na `main`
tocando `backend/**` ou `frontend/**` (as imagens têm que existir no
ghcr.io primeiro). Repita esses dois comandos sempre que quiser atualizar
para a versão mais recente publicada.

Se a rede `caddy_edge` não existir, o `up -d` recusa subir o `frontend`.
Nesse caso, crie a rede (seção 3).

## 7. Primeiro login

O backend popula o banco sozinho na primeira vez que sobe contra um banco
vazio (`DataSeeder`, roda uma única vez — checa se já existe algum tenant e,
se sim, não faz nada): cria o tenant "Escola de Tênis" já `Active` (sem
precisar passar pelo checkout do Stripe), os 4 pontos de check-in Wellhub já
combinados com o cliente, e um admin com o e-mail/senha de
`SEED_ADMIN_EMAIL`/`SEED_ADMIN_PASSWORD` (seção 4). Se essas duas variáveis
não estiverem definidas no `.env`, o `up -d` nem sobe (seção 4) — isso é de
propósito, pra não nascer em produção com a senha placeholder que existe no
código-fonte (`admin@escoladetenis.com` / `Trocar@123`, usada só em dev).

Depois do primeiro `up -d`, entre em `https://omniclub.run` com o e-mail e a
senha que você definiu em `SEED_ADMIN_EMAIL`/`SEED_ADMIN_PASSWORD`.

**Importante**: hoje não existe tela de "trocar senha" no produto. Se
precisar trocar a senha desse admin depois (ou de qualquer outro usuário),
o único jeito é editar o hash direto na coleção `admin_users` do Atlas (o
hash é bcrypt — `BCrypt.Net.BCrypt.HashPassword(novaSenha)`) ou, contanto
que ainda não haja dado real em produção, apagar o tenant e reiniciar o
backend para o `DataSeeder` rodar de novo com um novo valor de
`SEED_ADMIN_PASSWORD`.

## 8. Verificar

```bash
curl -I https://omniclub.run
curl -I https://omniclub.run/api/auth/login
```

Teste também no navegador — login com o admin da seção 7 e navegação pela
aplicação.

## 9. Visibilidade das imagens no GHCR

Por padrão, pacotes recém-criados no GHCR costumam nascer **privados**. Se a
VPS não tiver `docker login ghcr.io` configurado, o `pull` da seção 6 falha.
Duas opções:
- Tornar os pacotes `omniclub-backend`/`omniclub-frontend` públicos em
  `github.com/deangellissantiago?tab=packages` após o primeiro push — a VPS
  puxa sem autenticação.
- Ou manter privado e rodar `docker login ghcr.io` na VPS com um Personal
  Access Token (`read:packages`) antes do `pull`. É o que está configurado
  hoje: o login é feito uma vez na preparação da VPS.

## Depois de estar no ar

- **Webhook do Wellhub/Stripe**: atualize as URLs de webhook nos respectivos
  dashboards para apontar para `https://omniclub.run/api/...` (ver README
  para os paths exatos).
- **Backup do Mongo**: o banco vive no MongoDB Atlas, não num volume local —
  configure backup pelo próprio painel do Atlas (backups automáticos ou
  snapshots, conforme o tier do cluster).
- **Atualizar o deploy**: depois de um push/merge na `main`, o workflow
  builda e publica as imagens novas no GHCR sozinho — mas a VPS só atualiza
  quando você rodar de novo os dois comandos da seção 6 (`pull` + `up -d`).
