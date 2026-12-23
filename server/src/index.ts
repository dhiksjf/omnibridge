import { createApp } from './app.js';

const { app, config } = await createApp();

const shutdown = async (signal: string): Promise<void> => {
  app.log.info({ signal }, 'shutting down omnibridge relay');
  try {
    await app.close();
  } catch (err) {
    app.log.error({ err }, 'error during shutdown');
  } finally {
    process.exit(0);
  }
};

process.on('SIGTERM', () => void shutdown('SIGTERM'));
process.on('SIGINT', () => void shutdown('SIGINT'));
process.on('unhandledRejection', (reason) => {
  app.log.error({ err: reason }, 'unhandled rejection');
});

try {
  await app.listen({ port: config.port, host: config.host });
  app.log.info(
    { port: config.port, host: config.host, data_file: config.dataFile ?? 'memory', version: config.version },
    'omnibridge relay listening',
  );
} catch (err) {
  app.log.error({ err }, 'failed to start omnibridge relay');
  process.exit(1);
}
