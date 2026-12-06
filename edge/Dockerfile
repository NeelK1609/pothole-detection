# Generic x86/ARM image (Raspberry Pi 5, laptops, the docker-compose simulator).
FROM python:3.11-slim
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 POTHOLE_DATA_DIR=/data POTHOLE_LOG_JSON=1
RUN apt-get update && apt-get install -y --no-install-recommends libgl1 libglib2.0-0 \
 && rm -rf /var/lib/apt/lists/* && useradd -m -u 10001 edge && mkdir /data && chown edge /data
WORKDIR /app
COPY pyproject.toml ./
COPY pothole_edge ./pothole_edge
ARG EXTRAS=camera,serial
RUN pip install --no-cache-dir ".[${EXTRAS}]"
USER edge
VOLUME ["/data"]
ENTRYPOINT ["python", "-m", "pothole_edge"]
