FROM python:3.12-slim-bookworm

# tzdata: roombook uses zoneinfo and the slim image has no timezone database.
RUN apt-get update && apt-get install -y --no-install-recommends git tzdata && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY app/ /app/
