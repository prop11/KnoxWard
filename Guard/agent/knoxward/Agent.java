package knoxward;

import java.io.File;
import java.lang.classfile.ClassFile;
import java.lang.classfile.ClassTransform;
import java.lang.classfile.CodeBuilder;
import java.lang.classfile.CodeElement;
import java.lang.classfile.CodeTransform;
import java.lang.classfile.MethodModel;
import java.lang.classfile.MethodTransform;
import java.lang.classfile.instruction.ReturnInstruction;
import java.lang.constant.ClassDesc;
import java.lang.constant.ConstantDescs;
import java.lang.constant.MethodTypeDesc;
import java.lang.instrument.ClassFileTransformer;
import java.lang.instrument.Instrumentation;
import java.nio.file.Path;
import java.security.ProtectionDomain;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.jar.JarFile;

/** Started by KnoxWard with the game. Reports what Java mods touch and adds the KnoxWard menu. Mods aren't changed. */
public final class Agent implements ClassFileTransformer {
    private static final ClassDesc HOOK = ClassDesc.of("knoxward.boot.Hook");
    private static final ClassDesc MENU = ClassDesc.of("knoxward.Menu");
    private static final MethodTypeDesc HOOK_CALL = MethodTypeDesc.of(ConstantDescs.CD_void, ConstantDescs.CD_String,
        ConstantDescs.CD_Object, ConstantDescs.CD_Object);
    private static final MethodTypeDesc BOX = MethodTypeDesc.of(ConstantDescs.CD_Integer, ConstantDescs.CD_int);
    private static final int NONE = -1, INT = 100;

    /** Local variable slots of the target and of one more argument (NONE, or INT + n for an int in slot n). */
    record Point(String method, String descriptor, String action, int target, int extra) {}

    static final Map<String, List<Point>> POINTS = Map.ofEntries(
        Map.entry("java/io/FileInputStream", List.of(new Point("open", "(Ljava/lang/String;)V", "read", 1, NONE))),
        Map.entry("java/io/FileOutputStream", List.of(new Point("open", "(Ljava/lang/String;Z)V", "write", 1, NONE))),
        Map.entry("java/io/RandomAccessFile", List.of(new Point("open", "(Ljava/lang/String;I)V", "open", 1, INT + 2))),
        Map.entry("java/io/File", List.of(
            new Point("delete", "()Z", "delete", 0, NONE),
            new Point("deleteOnExit", "()V", "delete", 0, NONE),
            new Point("renameTo", "(Ljava/io/File;)Z", "move", 0, 1),
            new Point("createNewFile", "()Z", "write", 0, NONE),
            new Point("mkdir", "()Z", "create folder", 0, NONE))),
        Map.entry("java/nio/file/Files", List.of(
            new Point("newInputStream", "(Ljava/nio/file/Path;[Ljava/nio/file/OpenOption;)Ljava/io/InputStream;", "read", 0, NONE),
            new Point("newOutputStream", "(Ljava/nio/file/Path;[Ljava/nio/file/OpenOption;)Ljava/io/OutputStream;", "write", 0, NONE),
            new Point("newByteChannel", "(Ljava/nio/file/Path;Ljava/util/Set;[Ljava/nio/file/attribute/FileAttribute;)"
                + "Ljava/nio/channels/SeekableByteChannel;", "open", 0, 1),
            new Point("delete", "(Ljava/nio/file/Path;)V", "delete", 0, NONE),
            new Point("deleteIfExists", "(Ljava/nio/file/Path;)Z", "delete", 0, NONE),
            new Point("copy", "(Ljava/nio/file/Path;Ljava/nio/file/Path;[Ljava/nio/file/CopyOption;)Ljava/nio/file/Path;", "copy", 0, 1),
            new Point("move", "(Ljava/nio/file/Path;Ljava/nio/file/Path;[Ljava/nio/file/CopyOption;)Ljava/nio/file/Path;", "move", 0, 1),
            new Point("createDirectory", "(Ljava/nio/file/Path;[Ljava/nio/file/attribute/FileAttribute;)Ljava/nio/file/Path;",
                "create folder", 0, NONE))),
        Map.entry("java/nio/channels/FileChannel", List.of(
            new Point("open", "(Ljava/nio/file/Path;Ljava/util/Set;[Ljava/nio/file/attribute/FileAttribute;)"
                + "Ljava/nio/channels/FileChannel;", "open", 0, 1))),
        Map.entry("java/net/Socket", List.of(new Point("connect", "(Ljava/net/SocketAddress;I)V", "connect", 1, NONE))),
        Map.entry("sun/nio/ch/SocketChannelImpl", List.of(new Point("connect", "(Ljava/net/SocketAddress;)Z", "connect", 1, NONE))),
        Map.entry("sun/nio/ch/DatagramChannelImpl", List.of(
            new Point("send", "(Ljava/nio/ByteBuffer;Ljava/net/SocketAddress;)I", "connect", 2, NONE))),
        Map.entry("java/lang/ProcessBuilder", List.of(
            new Point("start", "([Ljava/lang/ProcessBuilder$Redirect;)Ljava/lang/Process;", "start program", 0, NONE))),
        Map.entry("java/lang/Runtime", List.of(
            new Point("load0", "(Ljava/lang/Class;Ljava/lang/String;)V", "load native code", 2, NONE),
            new Point("loadLibrary0", "(Ljava/lang/Class;Ljava/lang/String;)V", "load native code", 2, NONE))));

    /** The argument is the folder KnoxWard shares with the running game. */
    public static void premain(String folder, Instrumentation inst) throws Exception {
        File self = new File(Agent.class.getProtectionDomain().getCodeSource().getLocation().toURI());
        inst.appendToBootstrapClassLoaderSearch(new JarFile(new File(self.getParentFile(), "KnoxWardBoot.jar")));
        // Loads everything patching needs, so no class has to load while a Java class is being patched
        try (var in = File.class.getResourceAsStream("File.class")) {
            new Agent().patch("java/io/File", in.readAllBytes());
        }
        Monitor.start(Path.of(folder), self);
        inst.addTransformer(new Agent(), true);
        List<String> missing = new ArrayList<>();
        for (String name : POINTS.keySet()) {
            try {
                inst.retransformClasses(Class.forName(name.replace('/', '.'), false, null));
            } catch (Throwable t) {
                missing.add(name + " (" + t + ")");
            }
        }
        if (!missing.isEmpty()) System.out.println("[KnoxWard] Can't watch " + missing);
        System.out.println("[KnoxWard] Watching Java mods");
    }

    @Override
    public byte[] transform(ClassLoader loader, String name, Class<?> redefined, ProtectionDomain domain, byte[] bytes) {
        if (name == null || !("zombie/Lua/LuaManager".equals(name) || loader == null && POINTS.containsKey(name))) return null;
        try {
            return patch(name, bytes);
        } catch (Throwable t) {
            System.out.println("[KnoxWard] " + name + " left unchanged: " + t);
            return null;
        }
    }

    byte[] patch(String name, byte[] bytes) {
        ClassFile file = ClassFile.of();
        List<Point> points = POINTS.getOrDefault(name, List.of());
        int[] hit = {0};
        ClassTransform transform = (builder, element) -> {
            CodeTransform code = element instanceof MethodModel method ? change(method, points) : null;
            if (code == null) {
                builder.with(element);
                return;
            }
            hit[0]++;
            builder.transformMethod((MethodModel) element, MethodTransform.transformingCode(code));
        };
        byte[] out = file.transformClass(file.parse(bytes), transform);
        int wanted = Math.max(1, points.size());
        if (hit[0] != wanted) System.out.println("[KnoxWard] " + name + ": found " + hit[0] + " of " + wanted + " places to watch");
        return out;
    }

    private static CodeTransform change(MethodModel method, List<Point> points) {
        String name = method.methodName().stringValue(), type = method.methodType().stringValue();
        if (points.isEmpty()) return name.equals("LoadDirBase") && type.equals("()V") ? new MenuCall() : null;
        for (Point point : points) {
            if (point.method.equals(name) && point.descriptor.equals(type)) return new Entry(point);
        }
        return null;
    }

    private record Entry(Point point) implements CodeTransform {
        @Override
        public void atStart(CodeBuilder code) {
            code.ldc(point.action).aload(point.target);
            if (point.extra == NONE) code.aconst_null();
            else if (point.extra >= INT) code.iload(point.extra - INT).invokestatic(ConstantDescs.CD_Integer, "valueOf", BOX);
            else code.aload(point.extra);
            code.invokestatic(HOOK, "call", HOOK_CALL);
        }

        @Override
        public void accept(CodeBuilder code, CodeElement element) {
            code.with(element);
        }
    }

    // The game's Lua was just (re)loaded: main menu, a save, or a server's mod list
    private record MenuCall() implements CodeTransform {
        @Override
        public void accept(CodeBuilder code, CodeElement element) {
            if (element instanceof ReturnInstruction) code.invokestatic(MENU, "luaLoaded", MethodTypeDesc.of(ConstantDescs.CD_void));
            code.with(element);
        }
    }
}
