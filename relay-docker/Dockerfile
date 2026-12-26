FROM node:22-alpine

WORKDIR /app
COPY relay-docker/package.json ./
RUN npm install --omit=dev && npm cache clean --force

COPY relay-docker/server.mjs ./
COPY mobile-web/index.html mobile-web/mic.js ./public/

EXPOSE 8080
ENV PORT=8080
ENV STATIC_DIR=/app/public

CMD ["node", "server.mjs"]
