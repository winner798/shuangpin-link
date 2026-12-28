package io.github.winner798.keyboardpreview;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.Context;
import android.os.Bundle;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import java.io.ByteArrayOutputStream;
import java.nio.charset.StandardCharsets;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;

/** Seed the production encrypted preference in the throwaway emulator app. */
public class ShortcutSetup extends Instrumentation {
    @Override public void onCreate(Bundle args) {
        super.onCreate(args);
        start();
    }

    @Override public void onStart() {
        Bundle result = new Bundle();
        try {
            KeyGenerator generator = KeyGenerator.getInstance("AES", "AndroidKeyStore");
            generator.init(new KeyGenParameterSpec.Builder("shuangpin-shortcuts-v1",
                KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setKeySize(256).setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build());
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE, generator.generateKey());
            StringBuilder payload = new StringBuilder("yx\t");
            for (byte value : "ime-smoke@example.invalid".getBytes(StandardCharsets.US_ASCII)) {
                payload.append(Character.forDigit((value & 255) >> 4, 16));
                payload.append(Character.forDigit(value & 15, 16));
            }
            payload.append('\n');
            ByteArrayOutputStream record = new ByteArrayOutputStream();
            record.write(cipher.getIV());
            record.write(cipher.doFinal(payload.toString().getBytes(StandardCharsets.US_ASCII)));
            if (!getTargetContext().getSharedPreferences("ime_sync", Context.MODE_PRIVATE).edit()
                .putString("localShortcuts", Base64.encodeToString(record.toByteArray(), Base64.NO_WRAP)).commit())
                throw new AssertionError("Failed to store the encrypted fixture");
            result.putString("status", "Keystore-encrypted shortcut fixture ready");
            finish(Activity.RESULT_OK, result);
        } catch (Throwable error) {
            result.putString("error", error.toString());
            finish(Activity.RESULT_CANCELED, result);
        }
    }
}
