"""Train a binary classifier on the Stage 3 dataset and serve it via FastAPI."""

from __future__ import annotations

import argparse
from pathlib import Path
from typing import Any, Dict, Optional

import joblib
import pandas as pd
from fastapi import FastAPI
from pydantic import BaseModel
from sklearn.compose import ColumnTransformer
from sklearn.impute import SimpleImputer
from sklearn.linear_model import LogisticRegression
from sklearn.metrics import accuracy_score, f1_score, roc_auc_score
from sklearn.model_selection import train_test_split
from sklearn.pipeline import Pipeline
from sklearn.preprocessing import OneHotEncoder, StandardScaler


DATA_PATH = Path(__file__).with_name("utopia-stage3-data.csv")
MODEL_PATH = Path(__file__).with_name("model.joblib")


def load_dataset(path: Path) -> pd.DataFrame:
	"""Load the dataset from disk."""

	return pd.read_csv(path)


def build_pipeline() -> Pipeline:
	"""Create a preprocessing + classification pipeline."""

	numeric_features = ["Pclass", "Age", "SibSp", "Parch", "Fare"]
	categorical_features = ["Sex", "Occupation", "FavoriteColor", "Hobby"]

	numeric_transformer = Pipeline(
		steps=[
			("imputer", SimpleImputer(strategy="median")),
			("scaler", StandardScaler()),
		]
	)
	categorical_transformer = Pipeline(
		steps=[
			("imputer", SimpleImputer(strategy="most_frequent")),
			("encoder", OneHotEncoder(handle_unknown="ignore")),
		]
	)

	preprocessor = ColumnTransformer(
		transformers=[
			("num", numeric_transformer, numeric_features),
			("cat", categorical_transformer, categorical_features),
		]
	)

	classifier = LogisticRegression(max_iter=1000)

	return Pipeline(steps=[("preprocessor", preprocessor), ("classifier", classifier)])


def train_model(data_path: Path, model_path: Path) -> Dict[str, float]:
	"""Train the model and persist it to disk."""

	df = load_dataset(data_path)
	target = "Selected"
	feature_columns = [
		"Pclass",
		"Sex",
		"Age",
		"SibSp",
		"Parch",
		"Fare",
		"Occupation",
		"FavoriteColor",
		"Hobby",
	]

	X = df[feature_columns]
	y = df[target]

	X_train, X_test, y_train, y_test = train_test_split(
		X,
		y,
		test_size=0.2,
		random_state=42,
		stratify=y,
	)

	model = build_pipeline()
	model.fit(X_train, y_train)

	y_pred = model.predict(X_test)
	y_proba = model.predict_proba(X_test)[:, 1]

	metrics: Dict[str, float] = {
		"accuracy": accuracy_score(y_test, y_pred),
		"f1": f1_score(y_test, y_pred),
	}

	try:
		metrics["roc_auc"] = roc_auc_score(y_test, y_proba)
	except ValueError:
		metrics["roc_auc"] = float("nan")

	joblib.dump(model, model_path)

	print(f"Model saved to {model_path}")
	print(
		" | ".join(
			f"{name}={value:.3f}" if not pd.isna(value) else f"{name}=nan"
			for name, value in metrics.items()
		)
	)

	return metrics


def load_model(model_path: Path) -> Pipeline:
	"""Load the trained pipeline from disk."""

	return joblib.load(model_path)


class PredictionInput(BaseModel):
	Pclass: int
	Sex: str
	Age: Optional[float] = None
	SibSp: int
	Parch: int
	Fare: float
	Occupation: Optional[str] = None
	FavoriteColor: Optional[str] = None
	Hobby: Optional[str] = None


app = FastAPI(title="Utopia Stage 3 Model API")
_MODEL_CACHE: Dict[str, Optional[Pipeline]] = {"pipeline": None}


@app.on_event("startup")
def _load_on_startup() -> None:
	"""Ensure the model is ready before serving traffic."""

	if not MODEL_PATH.exists():
		train_model(DATA_PATH, MODEL_PATH)
	_MODEL_CACHE["pipeline"] = load_model(MODEL_PATH)


@app.get("/health")
def health() -> Dict[str, str]:
	return {"status": "ok"}


@app.post("/predict")
def predict(payload: PredictionInput) -> Dict[str, Any]:
	pipeline = _MODEL_CACHE.get("pipeline")
	if pipeline is None:
		raise RuntimeError("Model is not loaded. Restart the service.")

	incoming = pd.DataFrame([payload.model_dump()])
	proba = pipeline.predict_proba(incoming)[0, 1]
	prediction = int(proba >= 0.5)

	return {
		"selected": prediction,
		"selected_probability": round(float(proba), 6),
	}


def run_server(host: str, port: int) -> None:
	"""Start the FastAPI server via uvicorn."""

	import uvicorn

	uvicorn.run("main:app", host=host, port=port, reload=False, factory=False)


def parse_args() -> argparse.Namespace:
	parser = argparse.ArgumentParser(description=__doc__)
	subparsers = parser.add_subparsers(dest="command")

	train_parser = subparsers.add_parser("train", help="Train and persist the model")
	train_parser.add_argument(
		"--data-path",
		type=Path,
		default=DATA_PATH,
		help="Path to the training dataset",
	)
	train_parser.add_argument(
		"--model-path",
		type=Path,
		default=MODEL_PATH,
		help="Where to store the trained model",
	)

	serve_parser = subparsers.add_parser("serve", help="Launch the FastAPI service")
	serve_parser.add_argument("--host", default="0.0.0.0", help="Host interface to bind")
	serve_parser.add_argument("--port", type=int, default=8000, help="Port to listen on")

	parser.set_defaults(command="train")
	return parser.parse_args()


def main() -> None:
	args = parse_args()

	if args.command == "train":
		train_model(args.data_path, args.model_path)
	elif args.command == "serve":
		if not MODEL_PATH.exists():
			train_model(DATA_PATH, MODEL_PATH)
		run_server(args.host, args.port)
	else:
		raise ValueError(f"Unknown command: {args.command}")


if __name__ == "__main__":
	main()
