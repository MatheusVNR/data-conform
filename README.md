# DataConform

> **Plataforma SaaS B2B para pré-validação, auditoria estrutural e conformidade fiscal de planilhas CSV antes da importação em ERPs corporativos (TOTVS Protheus, SAP Business One, SAP S/4HANA, Senior ERP, Sankhya, Omie e ContaAzul).**

[![Live App](https://img.shields.io/badge/Live-dataconform.com.br-2563EB?logo=googlechrome&logoColor=white)](https://dataconform.com.br/)
[![CI](https://github.com/MatheusVNR/data-conform/actions/workflows/ci.yml/badge.svg)](https://github.com/MatheusVNR/data-conform/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![React 19](https://img.shields.io/badge/React-19-61DAFB?logo=react&logoColor=black)](https://react.dev/)
[![TypeScript](https://img.shields.io/badge/TypeScript-5.9-3178C6?logo=typescript&logoColor=white)](https://www.typescriptlang.org/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-17%2F18-4169E1?logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![Tests](https://img.shields.io/badge/Tests-129%20Passed%20(90%20xUnit%20%7C%2039%20Vitest)-16A34A)](https://github.com/MatheusVNR/data-conform/actions/workflows/ci.yml)

---

## Sumário

1. [Visão Geral e Proposta de Valor](#visão-geral-e-proposta-de-valor)
2. [Motor de Conformidade (18 Regras e 10 Perfis ERP)](#motor-de-conformidade-18-regras-e-10-perfis-erp)
3. [Engenharia, Segurança e Faturamento SaaS](#engenharia-segurança-e-faturamento-saas)
4. [Arquitetura e Estrutura do Repositório](#arquitetura-e-estrutura-do-repositório)
5. [Como Executar Localmente](#como-executar-localmente)
6. [Testes Automatizados e CI](#testes-automatizados-e-ci)
7. [Aviso Legal e Independência de Marcas](#aviso-legal-e-independência-de-marcas)

---

## Visão Geral e Proposta de Valor

Migrações de dados, implantações de ERP e rotinas recorrentes de BPO financeiro frequentemente travam em rotinas como `CRMA980`/`MATA030` (Protheus) ou DTW/DI API (SAP Business One) por causa de planilhas com CNPJ sem zeros à esquerda, dígitos verificadores inválidos, encoding ANSI corrompido, CEPs truncados ou chaves primárias duplicadas.

O **DataConform** atua como um *Quality Gate* determinístico antes da carga definitiva no ERP — disponível em produção em **[dataconform.com.br](https://dataconform.com.br/)**, com simulador interativo *client-side* na página inicial (sem necessidade de cadastro) e área autenticada multi-tenant para cargas reais.

| Desafio nas Cargas de ERP | Solução Implementada no DataConform |
| :--- | :--- |
| **Quebra de layout, encoding e delimitadores** | Parser em streaming compatível com **RFC 4180**, detecção automática de delimitadores (`,`, `;`, `\t`, `\|`), detecção de caracteres corrompidos (`\uFFFD`) e suporte nativo ao cabeçalho duplo do **SAP B1 DTW**. |
| **Erros fiscais e cadastrais silenciosos** | 18 regras determinísticas: cálculo matemático **Módulo 11** de CPF/CNPJ, validação de NCM (8 dígitos ou `AbsEntry` SAP), CEP (8 dígitos), 27 UFs + `EX` (exterior), telefones com DDD, e-mails, datas e bloqueio de valores negativos. |
| **Duplicidade em bases extensas** | Detecção de linhas repetidas e chaves primárias compostas de ERP (`A1_FILIAL+A1_COD+A1_LOJA`, `CardCode`, `ItemCode`, `CODPARC`, etc.) usando **XxHash64** em memória reduzida, com teto controlado de apontamentos persistidos. |
| **Governança, LGPD e evidência técnica** | Expurgo físico automático do arquivo CSV bruto em até 24h, sanitização contra *CSV Formula Injection*, laudo técnico em PDF, exportação CSV de inconsistências e trilha de auditoria por organização. |

---

## Motor de Conformidade (18 Regras e 10 Perfis ERP)

```mermaid
flowchart LR
    CSV["Upload CSV / TXT"] --> SEC["Sniffing Binário + Cotas do Plano"]
    SEC --> L1["Camada 1: Estrutural (RFC 4180 + UTF-8 + DTW)"]
    L1 --> L2["Camada 2: Semântica ERP (Módulo 11, NCM, CEP, UF, Chaves)"]
    L2 --> SAN["Sanitização Anti-Fórmula + Persistência (Teto 1.000 Issues)"]
    SAN --> OUT["Laudo Técnico PDF + Exportação CSV + Auditoria"]
```

### Perfis de Referência Suportados (10 Presets + Genérico)
* **TOTVS Protheus:** `SA1` (Clientes — `CRMA980`/`MATA030`), `SA2` (Fornecedores) e `SB1` (Produtos)
* **SAP Business One:** `OCRD` (Parceiros de Negócio — DTW/DI API) e `OITM` (Itens)
* **SAP S/4HANA:** `Business Partner` (`BP`)
* **Senior ERP:** `E085CLI` (Clientes)
* **Sankhya:** `TGFPAR` (Parceiros)
* **Omie:** Clientes e Fornecedores
* **ContaAzul:** Clientes
* **Genérico / Customizado:** Qualquer planilha CSV/TXT com colunas obrigatórias parametrizáveis

### Regras Implementadas no Motor ([`CsvValidatorService.cs`](backend/DataConform.Application/Services/CsvValidatorService.cs))
* **Estruturais e Codificação:** `EMPTY_FILE`, `ENCODING_CORRUPTION`, `EMPTY_HEADER_NAME`, `DUPLICATE_HEADER`, `REQUIRED_HEADER_MISSING`, `COLUMN_COUNT_MISMATCH`
* **Integridade de Lote e Chaves ERP:** `DUPLICATE_ROW` (`XxHash64`), `DUPLICATE_PRIMARY_KEY` (com suporte a chaves compostas por filial/loja)
* **Semânticas e Fiscais:** `REQUIRED_FIELD_MISSING` (isentando documento fiscal obrigatório em linhas estrangeiras `UF = EX`), `INVALID_DOCUMENT_FORMAT` (CPF/CNPJ Módulo 11), `INVALID_EMAIL_FORMAT`, `INVALID_NUMERIC_VALUE`, `NEGATIVE_AMOUNT_NOT_ALLOWED`, `INVALID_DATE_FORMAT`, `INVALID_UF_CODE`, `INVALID_CEP_FORMAT`, `INVALID_NCM_FORMAT`, `INVALID_PHONE_FORMAT`

---

## Engenharia, Segurança e Faturamento SaaS

* **Isolamento Multi-Tenant:** validação explícita de propriedade por organização (`ITenantAccessService`) em todos os endpoints + *Global Query Filters* no EF Core para `ImportFile` e `ValidationIssue`.
* **Autenticação e Criptografia:** senhas protegidas com **PBKDF2-SHA256** (`100.000` iterações + salt aleatório e comparação em tempo constante via `CryptographicOperations.FixedTimeEquals`), JWT Bearer HS256 com *fail-fast* de segredo em produção e proteção `X-Admin-Key` em tempo constante nas rotas administrativas.
* **Proteção contra Abuso e Consumo de Recursos:** *Rate Limiting* segmentado por política (Auth, Upload, Feedback, Webhook), bloqueio de binários/executáveis disfarçados por *magic bytes*, limites por plano aplicados no servidor (`5 MB / 25 MB / 50 MB`, concorrência de `2 / 5 / 10` validações simultâneas por Workspace e trava de `1` vs. até `10` Workspaces) e serviço em background de expurgo efêmero de 24h ([`EphemeralStorageCleanupService.cs`](backend/DataConform.Api/Services/EphemeralStorageCleanupService.cs)).
* **Ciclo Completo de Assinaturas Stripe:** criação dinâmica de sessões `/v1/checkout/sessions` (coleta fiscal BR, endereço e cupons promocionais), autoatendimento via `/v1/billing_portal/sessions`, verificação criptográfica `HMAC-SHA256` nos webhooks (`POST /api/webhooks/stripe`) com janela anti-replay de 300s, preservação de plano até `PlanExpiresAtUtc` em cancelamentos agendados (`CancelAtPeriodEnd`) e idempotência distribuída por índice único parcial no PostgreSQL (`IX_audit_logs_stripe_idempotency`).
* **SEO Programático (SSG):** gerador Node.js ([`frontend/scripts/seo/generate.mjs`](frontend/scripts/seo/generate.mjs)) produzindo 23 páginas estáticas otimizadas (hubs, layouts por ERP, regras de validação, `/precos/`, `/termos/` e `/privacidade/`) + `sitemap.xml` e `robots.txt`.

---

## Arquitetura e Estrutura do Repositório

Backend em **Clean Architecture (.NET 10 / C#)** e frontend SPA em **React 19 + TypeScript 5.9 + Vite 8**:

```text
data-conform/
├── backend/
│   ├── DataConform.Domain/          # Entidades de domínio e enums (PlanTier, FileStatus, IssueSeverity)
│   ├── DataConform.Application/     # Motor CsvValidatorService, regras de negócio, sanitização e DTOs
│   ├── DataConform.Infrastructure/  # EF Core 10, PostgreSQL (Npgsql), StripeBillingService, JWT e PBKDF2
│   ├── DataConform.Api/             # ASP.NET Core .NET 10 Minimal APIs, Rate Limiting, Healthchecks e Scalar (/docs)
│   └── tests/DataConform.UnitTests/ # 90 testes automatizados (xUnit) + fixtures versionadas de templates CSV
├── frontend/
│   ├── scripts/seo/                 # Gerador SSG das 23 páginas estáticas, sitemap.xml e robots.txt
│   └── src/
│       ├── components/              # Simulador client-side, Upload, Laudo PDF/CSV, Planos Stripe e Suporte
│       ├── services/api.ts          # Cliente HTTP tipado com JWT, timeout resiliente e warmup assíncrono
│       ├── types/index.ts           # Contratos TypeScript alinhados aos DTOs da API (zero `any`)
│       └── utils/                   # Motor de validação local do simulador e atribuição de origem (UTM)
├── .github/workflows/ci.yml         # Pipeline CI (.NET 10 Release + xUnit + ESLint + Vitest + Vite Build)
├── docker-compose.yml               # PostgreSQL local para desenvolvimento
├── docker-compose.prod.yml          # Orquestração completa de produção (API + Nginx)
└── render.yaml                      # Blueprint de infraestrutura (API Docker + Static Site)
```

---

## Como Executar Localmente

### Pré-requisitos
* [.NET SDK 10.0+](https://dotnet.microsoft.com/)
* [Node.js 22 LTS+](https://nodejs.org/)
* [Docker & Docker Compose](https://www.docker.com/) *(para o PostgreSQL local)*

### 1. Subir o banco de dados PostgreSQL local
```bash
git clone https://github.com/MatheusVNR/data-conform.git
cd data-conform
cp .env.example .env
docker compose up -d
```

### 2. Iniciar a API Backend (.NET 10)
As *migrations* do Entity Framework Core são aplicadas automaticamente na inicialização:
```bash
dotnet run --project backend/DataConform.Api --launch-profile http
```
* **API Base URL:** `http://localhost:5039`
* **Healthchecks:** `http://localhost:5039/health` e `http://localhost:5039/health/ready`
* **Documentação Interativa (Scalar UI):** `http://localhost:5039/docs`
* **OpenAPI JSON:** `http://localhost:5039/openapi/v1.json`

### 3. Iniciar o Frontend (React 19 + Vite)
Em outro terminal:
```bash
cd frontend
npm ci
npm run dev
```
* **Aplicação Web:** `http://localhost:5173`

---

## Testes Automatizados e CI

O pipeline em [`.github/workflows/ci.yml`](.github/workflows/ci.yml) executa integralmente a validação de backend e frontend a cada push/PR na branch `main`:

```bash
# Backend: compilação Release e 90 testes unitários (xUnit)
dotnet build backend/DataConform.sln --configuration Release
dotnet test backend/DataConform.sln --no-build --configuration Release

# Frontend: lint (ESLint), 39 testes unitários (Vitest) e build SSG + produção
cd frontend
npm run lint
npm test
npm run build
```

---

## Aviso Legal e Independência de Marcas

TOTVS®, Protheus®, SAP®, SAP Business One®, SAP S/4HANA®, Senior®, Sankhya®, Omie® e ContaAzul® são marcas registradas de seus respectivos proprietários. O DataConform é um software independente de pré-validação de planilhas CSV e não possui vínculo societário, parceria comercial ou homologação oficial dessas fabricantes.

© DataConform. Código-fonte publicado para demonstração técnica e portfólio; todos os direitos comerciais sobre a marca e o serviço em operação permanecem reservados.
