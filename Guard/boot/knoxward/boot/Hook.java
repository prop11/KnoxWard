package knoxward.boot;

/** What the patched Java classes call. Lives on the boot class path, so java.io and friends can see it. */
public final class Hook {
    public interface Check {
        void on(String action, Object target, Object extra) throws Throwable;
    }

    public static volatile Check check;

    private Hook() {}

    public static void call(String action, Object target, Object extra) throws Throwable {
        Check c = check;
        if (c != null) c.on(action, target, extra);
    }
}
