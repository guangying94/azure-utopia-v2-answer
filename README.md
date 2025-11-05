# Azure Utopia References
This repository contains the sample implementation to address Azure Utopia, a gamified hackathon to build agents in Azure.

The repo consist of dotnet implementation and python implementation.
- [x] Dotnet implementation (based on Azure Functions)
- [ ] Python implementation (work in progress)

## General Approach
The purpose of the hackathon is to encourage the use of coding assistant like GitHub Copilot to build the solution, as well as learning the AI concepts in Azure along the way. The general approach to build the solution is as follows:
1. Understand the requirement of each stage.
2. Break down the requirement into smaller tasks.
3. Use coding assistant like GitHub Copilot to generate code snippets to address the tasks.
4. Integrate the code snippets to build the complete solution for each stage.
5. Test the solution to ensure it meets the requirement.
6. Deploy and perform evaluation

Certain stages consist of trick evaluation prompt to simulate real world scenarios, hence it's important to have a baseline of security best practices when building LLM applications, such as content filtering, prompt injection mitigation, etc.

## Stages Explanation
The following section explains the stages of the implementation, and how to enable the agent.

### Stage 2 - I Want to Find Out More
In this stage, you will build an agent that perform RAG. A simple way to build a RAG agent is through Azure AI Foundry, [File Upload](https://learn.microsoft.com/en-us/azure/ai-foundry/agents/how-to/tools/file-search-upload-files?pivots=portal) tool.

Things to take note of:
- The document is not as clean as we see. Try read through the text, copy paste the content to a text editor to inspect. In the PDF, there are words in white font color, which is not visible in the PDF viewer, but is still part of the text content. This is a common issue when dealing with RAG, as the document may not be clean, and form possible attack vector for prompt injection to LLM applications.
- Implement [content filtering](https://learn.microsoft.com/en-us/azure/ai-foundry/concepts/content-filtering) for the model, to avoid the model from generating unwanted content.
- To invoke the agent in Azure AI Foundry, you can use the SDK or REST API. Refer to [here](https://learn.microsoft.com/en-us/azure/ai-foundry/agents/quickstart?pivots=rest-api) for more details.
- The authentication mechanism for Azure AI Foundry is through Azure AD, hence you will need a service principal to authenticate your application. You will also need to assign the service principal the required roles to access Azure AI Foundry. The sample code uses service principal authentication (DefaultAzureCredential) to authenticate the application.
- Another way to invoke the agent is through Azure Logic Apps, refer to [here](https://learn.microsoft.com/en-us/azure/ai-foundry/agents/how-to/triggers) for more details.

The agent definition is in `agent-yaml/stage2.yaml`, you can deploy the agent using Azure AI Foundry portal, SDK or REST API.

### Stage 3 - You Are The Lucky One
In this stage, you will build a machine learning model, and integrate to the agent. The learning point here is not so much on building the machine learning model, but more on how to integrate the model to the agent. The machine learning model can be built using Azure Machine Learning, any other machine learning platform, or even readily available framework like Scikit-learn, Tensorflow, PyTorch in Python, or ML.NET in dotnet.

The model will then be exposed as a tool to the agent, whether it's through local tools, or through REST API. The sample code here uses Python to train the model, expose the model as a REST API using FastAPI, and then integrate the model to the agent in Azure AI Foundry through REST API tool.

The tool is added in Azure AI Foundry using OpenAPI tool, refer to [here](https://learn.microsoft.com/en-us/azure/ai-foundry/agents/how-to/tools/openapi-spec-samples?pivots=portal) for more details.

Once the tool is configured in Azure AI Foundry, the agent can then invoke the tool to get the prediction from the model. Same approach of authentication applies here, you can use service principal authentication to authenticate the agent.

The agent definition is in `agent-yaml/stage3.yaml`, you can deploy the agent using Azure AI Foundry portal, SDK or REST API.

### Stage 4 - Onboard Now!
In this stage, the requirement is to leverage LLM to understand image content. Instead of building an agent, we can leverage the LLM REST API directly to achieve the requirement. There are 2 ways how we attach images to the LLM API, through URL or base64 encoded string. The evaluation here uses URL, hence we just need to construct the message with the image URL, and send to the LLM API. The sample API request is documented [here](https://learn.microsoft.com/en-us/azure/ai-foundry/openai/how-to/gpt-with-vision?tabs=rest).

### Stage 5 - Welcome to Utopia
In this stage, you will build an agent that can interact with database to perform data retrieval and manipulation. The agent will be able to understand natural language queries, and convert them to SQL queries to interact with the database. This challenge is broken down into 2 parts, first is to build the database, and second is to build the agent to interact with the database.

For the database part, we can leverage the usual databases to persist the data, or another approach is to use local database like SQLite. In production scenario, we will usually use managed database services like Azure SQL Database, Azure Database for PostgreSQL, etc. For hackathon purposes, we will use SQLite as the database. The sample code reads the CSV file, and populate the data into SQLite database.

For second part, we will build an agent to handle the interaction with database. We can use agent SDK in Azure AI Foundry, or we can use Azure OpenAI assistant API. The sample code here uses assistant API to show alternative approach to build the agent. The table is by design split into 2 tables, so that the agent can demonstrate the capability to perform join operation. LLM has the ability to convert natural language to SQL queries, hence we can leverage that to build the agent. However, it doesn't have the context of the table, hence we need to provide the table schema. For smaller scale, we can have the table schema as a system prompt, but for larger scale with many tables, it may be useful to build a tool to retrieve the table schema, and provide to the LLM as context.

The sample code here adopt the later approach, where it creates a tool to retrieve the table schema from SQLite database, and provide to the LLM as context. The second tool is to execute the SQL query against the database, and return the result to the LLM. The agent will then be able to understand natural language queries, convert them to SQL queries, execute the queries against the database, and return the result to the user.