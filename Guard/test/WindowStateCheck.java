package knoxward;

/** Given a window ID and on/off, changes it the way the game's borderless window is changed. */
public final class WindowStateCheck {
    public static void main(String[] args) throws Throwable {
        WindowState.fullscreen(Long.decode(args[0]), args[1].equals("on"));
    }
}
