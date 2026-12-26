FROM node:22-alpine

WORKDIR /app
COPY relay-docker/package.json ./
RUN npm install --omit=dev && npm cache clean --force

COPY relay-docker/server.mjs ./
COPY mobile-web/index.html mobile-web/mic.js ./public/
COPY mobile-web/vendor/lucide.min.js ./public/vendor/

EXPOSE 8080
ENV PORT=8080
ENV STATIC_DIR=/app/public

CMD ["node", "server.mjs"]
