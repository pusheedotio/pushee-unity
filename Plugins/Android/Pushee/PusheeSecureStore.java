package io.pushee.unity;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;

import java.nio.charset.StandardCharsets;
import java.security.KeyStore;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/**
 * The device secret, device id and SDK state (contract, Storage): SharedPreferences "pushee_secure",
 * each value AES-256-GCM encrypted with a non-exportable key in the Android Keystore. Implemented
 * directly on the platform APIs (API 23+) instead of the deprecated androidx.security:security-crypto.
 *
 * Exclude sharedpref/pushee_secure.xml from Auto Backup (README). If it is restored onto another
 * phone anyway, the Keystore key is missing there: the copy cannot be decrypted, is wiped and the
 * SDK starts as a new device. A decryption failure while the key exists is an error, never
 * "no value", so a known token's secret is never regenerated (contract rule 3).
 */
public final class PusheeSecureStore {
    private static final String PREFS = "pushee_secure";
    private static final String KEY_ALIAS = "pushee_secure_key";
    private static final String KEYSTORE = "AndroidKeyStore";
    private static final String TRANSFORMATION = "AES/GCM/NoPadding";
    private static final int IV_BYTES = 12;
    private static final int TAG_BITS = 128;

    private PusheeSecureStore() {
    }

    /** The stored value or null; throws when it exists but cannot be read. */
    public static synchronized String get(String key) throws Exception {
        SharedPreferences prefs = prefs();
        String stored = prefs.getString(key, null);
        if (stored == null) return null;
        SecretKey secretKey = existingKey();
        if (secretKey == null) {
            // Restored from a backup of another phone: the values are unreadable here.
            prefs.edit().clear().commit();
            return null;
        }
        byte[] blob = Base64.decode(stored, Base64.NO_WRAP);
        if (blob.length <= IV_BYTES) throw new IllegalStateException("Corrupt value.");
        Cipher cipher = Cipher.getInstance(TRANSFORMATION);
        cipher.init(Cipher.DECRYPT_MODE, secretKey, new GCMParameterSpec(TAG_BITS, blob, 0, IV_BYTES));
        byte[] plain = cipher.doFinal(blob, IV_BYTES, blob.length - IV_BYTES);
        return new String(plain, StandardCharsets.UTF_8);
    }

    public static synchronized void set(String key, String value) throws Exception {
        SecretKey secretKey = existingKey();
        if (secretKey == null) {
            // A new key makes any older values unreadable; drop them first.
            prefs().edit().clear().commit();
            secretKey = createKey();
        }
        Cipher cipher = Cipher.getInstance(TRANSFORMATION);
        cipher.init(Cipher.ENCRYPT_MODE, secretKey);
        byte[] iv = cipher.getIV();
        byte[] encrypted = cipher.doFinal(value.getBytes(StandardCharsets.UTF_8));
        byte[] blob = new byte[iv.length + encrypted.length];
        System.arraycopy(iv, 0, blob, 0, iv.length);
        System.arraycopy(encrypted, 0, blob, iv.length, encrypted.length);
        if (iv.length != IV_BYTES) throw new IllegalStateException("Unexpected IV length.");
        if (!prefs().edit().putString(key, Base64.encodeToString(blob, Base64.NO_WRAP)).commit()) {
            throw new IllegalStateException("The value could not be written.");
        }
    }

    public static synchronized void delete(String key) throws Exception {
        if (!prefs().edit().remove(key).commit()) {
            throw new IllegalStateException("The value could not be deleted.");
        }
    }

    private static SharedPreferences prefs() {
        return PusheeUnityBridge.context().getSharedPreferences(PREFS, Context.MODE_PRIVATE);
    }

    private static SecretKey existingKey() throws Exception {
        KeyStore keyStore = KeyStore.getInstance(KEYSTORE);
        keyStore.load(null);
        KeyStore.Entry entry = keyStore.getEntry(KEY_ALIAS, null);
        return entry instanceof KeyStore.SecretKeyEntry ? ((KeyStore.SecretKeyEntry) entry).getSecretKey() : null;
    }

    private static SecretKey createKey() throws Exception {
        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE);
        generator.init(new KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build());
        return generator.generateKey();
    }
}
