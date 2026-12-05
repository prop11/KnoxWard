package knoxward;

import java.io.File;
import java.nio.file.Path;
import zombie.GameWindow;

/** Lets KnoxWard close the game the way its own Quit does, so it saves first. */
final class Close {
    private static boolean started;

    private Close() {}

    /** Only once the game's Lua has loaded: touching GameWindow any earlier would start it too soon. */
    static synchronized void watch(Path folder) {
        if (started) return;
        started = true;
        File request = folder.resolve("close").toFile();
        Thread thread = new Thread(() -> {
            try {
                while (!request.exists()) Thread.sleep(500);
                request.delete();
                GameWindow.closeRequested = true;
            } catch (InterruptedException e) {
                // The game is closing anyway
            }
        }, "KnoxWard-Close");
        thread.setDaemon(true);
        thread.start();
    }
}
