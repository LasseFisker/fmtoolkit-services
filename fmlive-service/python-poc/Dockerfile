FROM python:3.13-slim

WORKDIR /app
COPY . .

EXPOSE 8765
CMD ["python", "server.py", "--host", "0.0.0.0", "--port", "8765"]
