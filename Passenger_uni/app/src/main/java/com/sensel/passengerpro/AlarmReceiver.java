package com.sensel.passengerpro;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;

public class AlarmReceiver extends BroadcastReceiver {
    @Override
    public void onReceive(Context context, Intent intent) {
        try {
            context.startService(new Intent(context, AlarmService.class));
        } catch (IllegalStateException | SecurityException ignored) {
            // Android 8+ blocks background startService when app is not in foreground.
        }
    }
}
