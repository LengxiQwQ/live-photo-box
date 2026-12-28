FROM node:22-bookworm-slim
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --omit=dev --ignore-scripts
COPY db.mjs server.mjs admin.mjs backup.mjs alerts.mjs ./
RUN mkdir /data && chown node:node /data
USER node
ENV INSIGHTS_DB=/data/insights.db INSIGHTS_BIND=0.0.0.0
EXPOSE 8080
CMD ["node", "server.mjs"]
