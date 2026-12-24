# Customer Feedback Analytics
[![Demo Video](https://img.shields.io/badge/Demo-YouTube-red?logo=youtube)](https://youtu.be/3y7FADlBmLs)

Feedback processing with sentiment analysis, translation, and auto-responses.

Stats/trends endpoints use stub data. Service Bus namespace/topic are demo defaults.

## Azure Functions (Node.js)

| Function | Trigger |
|----------|---------|
| ProcessFeedback | Service Bus Queue |
| FetchFeedbackStats | HTTP |
| AnalyzeTrends | HTTP |
| GenerateReport | HTTP |

**Failures:** When the translation fails or the language is not certain, the analysis uses the original text. It runs in the detected language where Text Analytics supports that language, and in English otherwise. Key phrases or entities that fail are left out. When OpenAI fails or is not set up, the reply comes from a template, and the processing log has the step `Auto-Response Generation` as `Failed` or `Skipped`. When the language detection or the sentiment analysis fails, a short list of words decides the sentiment, the priority is Medium, and the customer gets no reply. When a message has no `feedbackText` or the result cannot be sent, the run fails and Service Bus delivers the feedback again. After the maximum delivery count of the queue, the message goes to the dead-letter queue. Every attempt uses the feedback id as message id, so a topic with duplicate detection drops a result that arrives twice.

**Mixed feedback:** Feedback with good and bad sentences is Positive or Negative, whichever has the larger score, and a tie is Negative. The priority is Medium for Positive and High for Negative, whatever the score is. When it is Positive, the customer gets the neutral reply, because the text also has a complaint. The processing log marks such feedback as `mixed`.

**Report:** The favorability score is the share of positive feedback. The date and the default period follow the time zone of the schedule, Sydney, and so does the date in the customer e-mail. To use another one, change the schedule, GenerateReport, FetchFeedbackStats and `Build_Email_Body` in logic-feedback-processor.

**Tests:** `npm install && npm test` in `Code/Functions/func-feedback-demo2`

## Logic Apps

| Logic App | Trigger |
|-----------|---------|
| logic-feedback-processor | Service Bus Topic |
| logic-daily-analytics | Recurrence (8 AM in Sydney) |

## D365 Components

| Component | Type |
|-----------|------|
| CustomerFeedback | Entity |
| FeedbackActivityLog | Entity |
| Copilot Bot | Feedback submission/status |

## Configuration

| Setting | Purpose |
|---------|---------|
| COGNITIVE_ENDPOINT | Text Analytics |
| COGNITIVE_KEY | Text Analytics key |
| TRANSLATOR_KEY | Translator key |
| TRANSLATOR_REGION | Azure region of the Translator resource (default `eastus`) |
| OPENAI_ENDPOINT | Address of the resource with the model deployment, `https://<resource>.openai.azure.com` |
| OPENAI_KEY | OpenAI key |
| OPENAI_DEPLOYMENT | Name of the model deployment (default `gpt-6-luna`) |
| sb-feedback-demo_RootManageSharedAccessKey_SERVICEBUS | Service Bus connection string, for the queue trigger and for sending to the topic |

## Deployment

`Code/Infrastructure/arm-template.json` is an export of the demo resource group, for reference only. It has placeholders for the subscription ids, and it does not contain the Service Bus namespace or the settings of the function app.

**Service Bus:** queue `feedback-incoming`, topic `feedback-analyzed` with the subscriptions `all-feedback` (Logic App) and `negative-feedback` (flow "Alert Teams on Negative Feedback" in the solution). In `negative-feedback`, replace the default filter, which lets every message through, with the SQL filter `sys.Label = 'Negative'`. Turn on duplicate detection when you create the topic, because it cannot be turned on later.

**OpenAI:** deploy a chat model that can return at least 25,000 tokens, for example `gpt-6-luna` as in `Code/Infrastructure/arm-template.json`. The FDD names GPT-3.5 Turbo instead. Microsoft retires every model after some time ([dates](https://learn.microsoft.com/azure/foundry/openai/concepts/model-retirement-schedule)). With automatic upgrades, the deployment has moved to a newer model by then and kept its name, so check the replies after an upgrade. Without an upgrade, customers only get the reply from the template from that date on, until you deploy a newer model and enter its deployment in `OPENAI_DEPLOYMENT`.

**Functions:** run this in this folder:

```bash
(cd Code/Functions/func-feedback-demo2 && npm install --omit=dev && func azure functionapp publish func-feedback-demo2 --javascript)
```

**Logic Apps:** in the code view of the Azure portal, replace the `definition` with the one from the file in `Code/LogicApps`, and keep the `parameters` with your connections. The files belong to the demo environment, so enter your own organization URL, function URLs and function keys. In `logic-daily-analytics`, also enter the e-mail address and the Teams channel for the daily report.

## Documentation

- [Video](https://youtu.be/3y7FADlBmLs)
- [Architecture](./Documentation/Customer%20Feedback%20Solution%20Architecture.PNG)
- [FDD](./Documentation/DEMO_Customer_Feedback_Analytics_FDD_v1.0.pdf)
