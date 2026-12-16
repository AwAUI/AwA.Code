// A forcibly stopped Extension Host cannot run extension deactivation.
process.once('disconnect', () => process.exit(0));
