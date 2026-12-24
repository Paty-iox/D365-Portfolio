# Dynamics 365 & Power Platform Portfolio

[![Tests](https://github.com/Paty-iox/D365-Portfolio/actions/workflows/tests.yml/badge.svg)](https://github.com/Paty-iox/D365-Portfolio/actions/workflows/tests.yml)
[![Build Plugins](https://github.com/Paty-iox/D365-Portfolio/actions/workflows/build-plugins.yml/badge.svg)](https://github.com/Paty-iox/D365-Portfolio/actions/workflows/build-plugins.yml)

Power Platform projects with Dataverse plugins, Azure Functions, PCF controls, and AI integrations.

> All projects are original demos, not derived from client or employer work.

---

## Projects

### [Apex Claims](./ApexClaims/)
[![Demo Video](https://img.shields.io/badge/Demo-YouTube-red?logo=youtube)](https://youtu.be/v14AGGMQdQw)

Claims processing with fraud scoring, geocoding, and weather lookup.

| Component | Technology |
|-----------|------------|
| Plugins | C# .NET Framework 4.8 |
| PCF Control | React/TypeScript |
| Azure Functions | Node.js |
| Portal | Power Pages |

---

### [Feedback Demo](./FeedbackDemo/)
[![Demo Video](https://img.shields.io/badge/Demo-YouTube-red?logo=youtube)](https://youtu.be/3y7FADlBmLs)

Feedback processing with sentiment analysis, translation, and auto-responses.

| Component | Technology |
|-----------|------------|
| Azure Functions | Node.js |
| Logic Apps | Dataverse/Email/Teams |
| Azure AI | Cognitive Services, OpenAI |
| Copilot | Feedback bot |

---

### [Contoso Vendor Risk](./ContosoDemo/)
[![Demo Video](https://img.shields.io/badge/Demo-YouTube-red?logo=youtube)](https://www.youtube.com/watch?v=RmbmR1eiafc)

Vendor risk management with multi-factor scoring, compliance tracking, and ERP integration via virtual tables.

| Component | Technology |
|-----------|------------|
| Plugins | C# .NET Framework 4.8 |
| Azure Functions | .NET 10 Isolated (OData v4) |
| Cloud Flows | Power Automate (6 flows, 4 of them for Copilot) |
| Desktop Flow | Power Automate Desktop (RPA) |
| UI | Model-driven App, Canvas App |
| Infrastructure | Azure SQL, ARM Template |

---

### [RAG Knowledge Base](./RAGKnowledgeBase/)

RAG retrieval system for Microsoft Dynamics 365, Power Platform, and Azure documentation. Hybrid search with re-ranking, conversation memory, and a Streamlit web UI.

| Component | Technology |
|-----------|------------|
| RAG Pipeline | LangChain, ChromaDB |
| Search | Hybrid (Vector + BM25), FlashRank Re-ranker |
| LLM | OpenAI (gpt-4o-mini) or Ollama (local) |
| Embeddings | OpenAI text-embedding-3-small |
| UI | Streamlit |
| Memory | ConversationBufferWindowMemory |

---

### [Power BI Reports](./PBI/)
[![Demo Video](https://img.shields.io/badge/Demo-YouTube-red?logo=youtube)](https://youtu.be/X2voYGrieos)

Commerce performance dashboard using [UK E-Commerce dataset](https://www.kaggle.com/datasets/atharvaarya25/e-commerce-analysis-uk).

---

## Repository Structure

```
D365-Portfolio/
├── ApexClaims/
│   ├── Code/
│   │   ├── AzureFunctions/
│   │   ├── PCF/
│   │   ├── Plugins/
│   │   ├── PortalTests/
│   │   └── WebResources/
│   ├── Portal/
│   └── Solutions/
├── ContosoDemo/
│   ├── Code/
│   │   ├── Contoso.VendorRisk.Plugins/
│   │   ├── Contoso.VendorRisk.Plugins.Tests/
│   │   ├── ContosoErpODataApi/
│   │   └── ContosoErpODataApi.Tests/
│   ├── Documentation/
│   ├── Infrastructure/
│   └── Solutions/
├── FeedbackDemo/
│   ├── Code/
│   │   ├── Functions/
│   │   └── LogicApps/
│   └── Solutions/
├── RAGKnowledgeBase/
│   ├── app.py
│   ├── config.py
│   ├── query.py
│   ├── ingest.py
│   ├── fetch_docs.py
│   └── test_*.py
├── PBI/
├── docs/adr/
└── .github/workflows/
```

## Stack

**Power Platform:** D365 CE, Model-driven Apps, Canvas Apps, Power Automate, Power Automate Desktop (RPA), Power Pages, Copilot Studio, Power BI

**Azure:** Functions, Logic Apps, SQL Database, Cognitive Services, OpenAI, Service Bus, Maps, ARM Templates

**AI/ML:** LangChain, ChromaDB, FlashRank, OpenAI API, Ollama

**Dev:** C# .NET Framework 4.8, .NET 10 Isolated, TypeScript/React, JavaScript, Python, OData v4, pac CLI

## Author

**Patrick Y**
