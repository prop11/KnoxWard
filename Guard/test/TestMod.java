package testmod;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.RandomAccessFile;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.channels.FileChannel;
import java.nio.channels.SocketChannel;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.StandardOpenOption;

/** Does one of everything the monitor watches. Loaded from its own jar, like a mod. */
public final class TestMod {
    public interface Act { void run() throws Throwable; }

    public static Object[][] acts(Path dir) {
        Path file = dir.resolve("mod.txt");
        return new Object[][] {
            {"write", (Act) () -> Files.writeString(file, "x")},
            {"read", (Act) () -> Files.readString(file)},
            {"write", (Act) () -> new FileOutputStream(file.toFile()).close()},
            {"read", (Act) () -> new FileInputStream(file.toFile()).close()},
            {"write", (Act) () -> new RandomAccessFile(file.toFile(), "rw").close()},
            {"read", (Act) () -> FileChannel.open(file, StandardOpenOption.READ).close()},
            {"read", (Act) () -> Files.class.getMethod("readAllBytes", Path.class).invoke(null, file)},
            {"copy", (Act) () -> Files.copy(file, dir.resolve("copy.txt"))},
            {"delete", (Act) () -> Files.deleteIfExists(dir.resolve("copy.txt"))},
            {"create folder", (Act) () -> new File(dir.toFile(), "made").mkdir()},
            {"delete", (Act) () -> new File(dir.toFile(), "made").delete()},
            {"connect", (Act) () -> { try (Socket s = new Socket()) { s.connect(new InetSocketAddress("127.0.0.1", 1), 200); } }},
            {"connect", (Act) () -> { try (SocketChannel s = SocketChannel.open()) { s.connect(new InetSocketAddress("127.0.0.1", 1)); } }},
            {"start program", (Act) () -> new ProcessBuilder("no-such-program-knoxward").start()},
            {"start program", (Act) () -> Runtime.getRuntime().exec(new String[] {"no-such-program-knoxward"})},
            {"load native code", (Act) () -> System.load(dir.resolve("missing.dll").toString())},
        };
    }
}
