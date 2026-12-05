package knoxward;

import org.lwjgl.glfw.GLFWNativeX11;
import org.lwjglx.opengl.Display;

/** On Linux the game's borderless window is an ordinary window, so desktops like KDE keep the taskbar on top of it. */
final class Borderless {
    private static boolean started;

    private Borderless() {}

    static synchronized void watch() {
        if (started || !System.getProperty("os.name").startsWith("Linux")) return;
        started = true;
        Thread thread = new Thread(() -> {
            long covering = 0;
            try {
                while (true) {
                    long window = Display.getWindow();
                    boolean exclusive = window != 0 && Display.isFullscreen();
                    long wanted = window != 0 && !exclusive && Display.isBorderlessWindow() ? GLFWNativeX11.glfwGetX11Window(window) : 0;
                    if (wanted != covering) {
                        if (wanted != 0) WindowState.fullscreen(wanted, true);
                        else if (!exclusive) WindowState.fullscreen(covering, false);
                        covering = wanted;
                    }
                    Thread.sleep(1000);
                }
            } catch (Throwable t) {
                System.out.println("[KnoxWard] The taskbar may stay above a borderless window: " + t);
            }
        }, "KnoxWard-Borderless");
        thread.setDaemon(true);
        thread.start();
    }
}
