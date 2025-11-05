# Stage 3 Model

## Setup

- `python -m venv .venv && source .venv/bin/activate`
- `pip install -r requirements.txt`

## Train

- `python main.py train`
- Outputs accuracy, F1, ROC-AUC and stores `model.joblib`

## Serve

- `python main.py serve --host 0.0.0.0 --port 8000`
- Service retrains automatically if `model.joblib` is missing

## API

- `GET /health` → `{ "status": "ok" }`
- `POST /predict`
	- Body fields: `Pclass` (int), `Sex` (str), `Age` (float, optional), `SibSp` (int), `Parch` (int), `Fare` (float), `Occupation` (str, optional), `FavoriteColor` (str, optional), `Hobby` (str, optional)
	- Response: `{ "selected": 0|1, "selected_probability": float }`
- Example:

```bash
curl -X POST http://localhost:8000/predict \
	-H "Content-Type: application/json" \
	-d '{
				"Pclass": 1,
				"Sex": "female",
				"Age": 28,
				"SibSp": 0,
				"Parch": 0,
				"Fare": 83.0,
				"Occupation": "Architect",
				"FavoriteColor": "Blue",
				"Hobby": "Knitting"
			}'
```

## Prompt Used
### Prompt 1: To train the model
i want to use train a binary classification model and expose the model as a rest api via fast api. my dataset is in utopia-stage3-data.csv, study the header and top 10 rows to understand the data. i want to develop a binary classification model to predict the column 'Selected'. you are free to decide what column is useful to train this model. once the model is trained, expose it as a rest api, then document the steps and api specs in readme.md. keep everything concise and simple.

### Prompt 2: To create Dockerfile and deploy
i have the model trained in model.joblib. now i want to deploy this as a container. create me a dockerfile where i can deploy this into azure container apps easily as rest api.