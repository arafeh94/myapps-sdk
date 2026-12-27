// My Apps SDK for Android: one file, for any app of the store. Copy it into the app; nothing else is needed.
// The app needs no internet permission: everything goes through My Apps on the same phone. In the manifest it needs:
//     <queries><package android:name="com.arafeh.myapps" /></queries>
// How to use it: https://github.com/arafeh94/myapps-sdk    MIT licence
package com.arafeh.myapps.sdk

import android.content.ContentProviderClient
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.database.sqlite.SQLiteDatabase
import android.database.sqlite.SQLiteOpenHelper
import android.net.Uri
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.ParcelFileDescriptor
import android.os.RemoteException
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.Closeable
import java.io.FileInputStream
import java.io.IOException
import java.io.InputStream
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Semaphore
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread
import kotlin.random.Random

/** One thing that changed. [text] is null when it was deleted. [at] is when, in milliseconds since 1970; 0 means now. */
class CloudChange(val id: String, val text: String?, val at: Long = 0)

enum class CloudStatus { SignedOut, Connecting, UpToDate, Offline, Full }

/** What My Apps or its server answered when something was refused. */
class CloudException(message: String, val code: String? = null, cause: Throwable? = null) : IOException(message, cause)

/** Everything here is called on the main thread. */
interface CloudListener {
    /** Other devices changed these. They count as received when this returns; if it throws, they come again. */
    fun changed(changes: List<CloudChange>)
    /**
     * The account has not seen this phone's data yet: after signing in, or when the app was removed from the account. Call save for
     * everything the app has, with the time each thing really changed, so that newer things from other devices win.
     */
    fun sendEverything()
    /** This app was signed out, here, in My Apps or from another device. The app's own data stays. */
    fun signedOut() {}
    fun status(status: CloudStatus) {}
}

/**
 * Sign in, save, delete, and hear what other devices changed. Saving never waits for the internet: changes are kept on this phone
 * until they are sent. Make one for the whole app, call [start] once, and set [live] while the person sees the app.
 */
class Cloud(context: Context, private val listener: CloudListener, database: String? = "myapps-cloud.db", private val door: Door = MyAppsDoor(context.applicationContext), private val log: (Throwable) -> Unit = {}) {
    private val app = context.applicationContext
    private val db = Store(app, database).writableDatabase
    private val gate = Any()
    private val main = Handler(Looper.getMainLooper())
    private val wake = Semaphore(0)
    private var name: String? = null; private var email: String? = null; private var epoch: String? = null
    private var signedIn = false; private var fresh = false; private var asked = false
    private var last = 0L; private var newest = 0L; private var clock = 0L
    private var turn = 0; private var started = false; private var closed = false
    private var now = CloudStatus.SignedOut
    private var line: Closeable? = null; private var listening = false; private var wanted = false

    init {
        val s = HashMap<String, String>()
        db.rawQuery("SELECT k, v FROM state", null).use { while (it.moveToNext()) s[it.getString(0)] = it.getString(1) }
        if (s["signedIn"] == "1") {
            signedIn = true; name = s["name"]; email = s["email"]; epoch = s["epoch"]; fresh = s["fresh"] == "1"
            last = s["last"]?.toLong() ?: 0; newest = s["newest"]?.toLong() ?: 0; now = CloudStatus.Connecting
        }
    }

    val isSignedIn get() = synchronized(gate) { signedIn }
    val accountName get() = synchronized(gate) { name }
    val accountEmail get() = synchronized(gate) { email }
    val status get() = synchronized(gate) { now }
    /** Everything the account has is still on its way to this phone for the first time. */
    val firstTime get() = synchronized(gate) { signedIn && fresh }
    /** How many changes were not sent yet. */
    val notSent get() = db.compileStatement("SELECT count(*) FROM outbox").use { it.simpleQueryForLong().toInt() }

    fun start() {
        synchronized(gate) { if (started) return; started = true }
        thread(name = "My Apps sync", isDaemon = true) { work() }
        wake.release()
    }

    /** On while the person sees the app: then changes from other devices arrive at once. Saved changes are sent either way. */
    var live: Boolean
        get() = synchronized(gate) { wanted }
        set(on) {
            val stop = synchronized(gate) {
                if (wanted == on || closed) return
                wanted = on
                if (on && !listening) { listening = true; thread(name = "My Apps listening", isDaemon = true) { listen() } }
                if (on) null else line
            }
            if (on) wake.release() else closeQuietly(stop)
        }

    // ---------------- saving ----------------

    fun save(id: String, text: String) = save(listOf(CloudChange(id, text)))
    fun delete(id: String) = save(listOf(CloudChange(id, null)))
    fun save(changes: List<CloudChange>) {
        for (c in changes) {
            require(goodId.matches(c.id)) { "An id has 1 to 100 letters, digits or _ . : -" }
            require(c.text == null || c.text.length <= MAX_ITEM / 3 || c.text.toByteArray().size <= MAX_ITEM) { "Too big to sync: ${c.id}" }
        }
        if (changes.isEmpty()) return
        synchronized(gate) {
            if (!signedIn) return // after signing in, sendEverything brings it all
            db.beginTransaction()
            try {
                for (c in changes) {
                    // Never older than what this phone already received, even when its clock is behind.
                    val at = if (c.at == 0L) maxOf(System.currentTimeMillis() + clock, newest + 1).also { newest = it } else c.at
                    if ((waiting(c.id) ?: Long.MIN_VALUE) > at) continue
                    db.insertWithOnConflict("outbox", null, ContentValues().apply { put("id", c.id); put("at", at); put("text", c.text) }, SQLiteDatabase.CONFLICT_REPLACE)
                }
                write(); db.setTransactionSuccessful()
            } finally { db.endTransaction() }
        }
        wake.release()
    }
    private fun waiting(id: String): Long? = db.rawQuery("SELECT at FROM outbox WHERE id = ?", arrayOf(id)).use { if (it.moveToFirst()) it.getLong(0) else null }

    // ---------------- signing in and out ----------------

    /** My Apps is on this phone and really is My Apps. Without it nobody can sign in: offer [openMyApps], which then opens its page. */
    val hasMyApps get() = app.packageManager.checkSignatures(app.packageName, MY_APPS) == PackageManager.SIGNATURE_MATCH
    /** My Apps is here, but from before other apps could sign in with it. */
    val oldMyApps get() = hasMyApps && app.packageManager.resolveContentProvider(AUTHORITY, 0) == null

    /** Start this for a result; My Apps asks the person. Then give what came back to [signedIn]. Null when My Apps is missing or old. */
    fun signInIntent(): Intent? = if (hasMyApps && !oldMyApps) Intent(SIGN_IN).setPackage(MY_APPS) else null

    /** With the result of [signInIntent], only when it was RESULT_OK. */
    fun signedIn(result: Intent?) {
        synchronized(gate) {
            signedIn = true; name = result?.getStringExtra("name"); email = result?.getStringExtra("email")
            startAgain(); turn++; db.delete("outbox", null, null); write()
        }
        hangUp(); say(CloudStatus.Connecting); wake.release()
    }

    /** The person's account in My Apps, or the page to get My Apps. */
    fun openMyApps(): Intent = (if (hasMyApps) app.packageManager.getLaunchIntentForPackage(MY_APPS)?.putExtra("account", true) else null ?: Intent(Intent.ACTION_VIEW, Uri.parse(PAGE)))
        .let { it ?: Intent(Intent.ACTION_VIEW, Uri.parse(PAGE)) }.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)

    /** Signs this app out on this phone, also when the server can't be reached. */
    fun signOut() {
        thread(name = "My Apps sign-out") {
            try { ask("POST /v1/sign-out", JSONObject()) } catch (e: IOException) { log(e) }
            forget(synchronized(gate) { turn })
        }
    }

    private fun forget(t: Int) {
        synchronized(gate) {
            if (!signedIn || t != turn) return
            signedIn = false; name = null; email = null; startAgain(); fresh = false; turn++; db.delete("outbox", null, null); write()
        }
        hangUp(); say(CloudStatus.SignedOut)
        main.post { listener.signedOut() }
    }

    // ---------------- sending and receiving ----------------

    private fun work() {
        var wait = 0L
        while (true) {
            if (wait == 0L) wake.acquire() else wake.tryAcquire(wait, TimeUnit.MILLISECONDS)
            wake.drainPermits()
            val (on, t) = synchronized(gate) { if (closed) return; signedIn to turn }
            if (!on) { wait = 0; continue }
            if (status != CloudStatus.UpToDate) say(CloudStatus.Connecting)
            try {
                Thread.sleep(200) // things often change together
                if (synchronized(gate) { t == turn && fresh && !asked }) {
                    onMain { listener.sendEverything() }
                    synchronized(gate) { if (t == turn) asked = true }
                }
                var full = false
                try { while (send(t)) { /* more */ } } catch (e: CloudException) { if (e.code != "full") throw e; full = true }
                while (receive(t)) { /* more */ }
                if (synchronized(gate) { t != turn }) { wake.release(); wait = 0; continue }
                say(if (full) CloudStatus.Full else CloudStatus.UpToDate); wait = if (full) 5 * 60_000L else 0
            } catch (e: Exception) {
                if (synchronized(gate) { closed }) return
                log(e)
                if (e is CloudException && e.code == "signed-out") { forget(t); wait = 0; continue }
                say(CloudStatus.Offline); wait = minOf(5 * 60_000L, maxOf(1000L, wait * 2)) + Random.nextLong(500)
            }
        }
    }

    /** Sends one batch. True when there may be more. */
    private fun send(t: Int): Boolean {
        val sent = ArrayList<Pair<Long, String>>(); val changes = JSONArray(); val body = JSONObject()
        synchronized(gate) {
            if (t != turn) return false
            var size = 0
            db.rawQuery("SELECT n, id, at, text FROM outbox ORDER BY at, n LIMIT $BATCH", null).use {
                while (it.moveToNext()) {
                    val text = if (it.isNull(3)) null else it.getString(3)
                    size += 100 + (text?.length ?: 0) * 2
                    if (sent.isNotEmpty() && size > BATCH_BYTES) break
                    sent.add(it.getLong(0) to it.getString(1)); changes.put(JSONObject().put("id", it.getString(1)).put("at", it.getLong(2)).put("data", text ?: JSONObject.NULL))
                }
            }
            if (sent.isEmpty()) return false
            body.put("changes", changes); epoch?.let { body.put("epoch", it) }
        }
        val answer = ask("POST /v1/sync", body)
        synchronized(gate) {
            if (t != turn) return false
            if (answer.has("reset")) { startAgain(); write(); wake.release(); return false }
            db.beginTransaction()
            try {
                sent.forEach { db.delete("outbox", "n = ?", arrayOf("${it.first}")) } // one that changed again meanwhile has another number, and stays
                if (epoch == null) epoch = answer.getString("epoch")
                write(); db.setTransactionSuccessful()
            } finally { db.endTransaction() }
        }
        return notSent > 0
    }

    /** Gets one page of what is new. True when there is more. */
    private fun receive(t: Int): Boolean {
        val (path, all) = synchronized(gate) {
            if (t != turn || (fresh && !asked)) return false
            "GET /v1/sync?after=$last" + (epoch?.let { "&epoch=$it" } ?: "") to fresh
        }
        val answer = ask(path, null)
        if (answer.has("reset")) { synchronized(gate) { if (t == turn) { startAgain(); write(); wake.release() } }; return false }
        val list = ArrayList<CloudChange>(); var top = 0L; val changes = answer.getJSONArray("changes")
        synchronized(gate) {
            for (i in 0 until changes.length()) {
                val c = changes.getJSONObject(i); val at = c.getLong("at"); val id = c.getString("id")
                top = maxOf(top, at)
                if (c.getBoolean("mine") && !all) continue         // this phone sent it
                if ((waiting(id) ?: Long.MIN_VALUE) >= at) continue // changed here since; that one is on its way
                list.add(CloudChange(id, if (c.isNull("data")) null else c.getString("data"), at))
            }
        }
        if (list.isNotEmpty()) onMain { if (synchronized(gate) { t == turn }) listener.changed(list) }
        synchronized(gate) {
            if (t != turn) return false
            val more = answer.getBoolean("more")
            epoch = answer.getString("epoch"); last = answer.getLong("last"); newest = maxOf(newest, top); if (!more) fresh = false
            write(); return more
        }
    }

    /** Nothing this phone knows about the account's numbers counts any more. */
    private fun startAgain() { epoch = null; last = 0; fresh = true; asked = false }

    /** While [live]: one open connection on which the server says "something changed". */
    private fun listen() {
        var wait = 1000L; var again = false
        while (true) {
            val on = synchronized(gate) { if (!wanted || closed) { listening = false; return }; signedIn }
            if (on) {
                if (again) wake.release() // something may have changed while nobody listened
                try {
                    val a = door.ask("GET /v1/listen", null)
                    if (a.status != 200) a.body.close()
                    else {
                        val keep = synchronized(gate) { line = a.body; wanted && signedIn && !closed }
                        if (keep) a.body.bufferedReader().forEachLine { if (it == "event: ready" || it == "event: changed" || it == "event: signed-out") { wait = 1000; wake.release() } }
                        closeQuietly(a.body)
                    }
                    if (a.status == 401) wake.release()
                } catch (e: Exception) { if (synchronized(gate) { wanted && !closed }) log(e) } // otherwise it was hung up here
                synchronized(gate) { line = null }
                again = true
            }
            var slept = 0L; val rest = if (on) wait + Random.nextLong(500) else 500
            while (slept < rest && synchronized(gate) { wanted && !closed }) { Thread.sleep(100); slept += 100 }
            if (on) wait = minOf(5 * 60_000L, wait * 2)
        }
    }
    private fun hangUp() = closeQuietly(synchronized(gate) { line })
    /** Closing can wait for a read that is going on, so never on the caller's thread. */
    private fun closeQuietly(c: Closeable?) { if (c != null) thread(isDaemon = true) { try { c.close() } catch (_: IOException) { } } }

    private fun ask(what: String, body: JSONObject?): JSONObject {
        val a = door.ask(what, body?.toString())
        if (a.status == 0) { a.body.close(); throw CloudException("Can't reach My Apps.", "offline") }
        if (a.date > 0) synchronized(gate) { val off = a.date - System.currentTimeMillis(); clock = if (off in -5000..5000) 0 else off }
        val text = a.body.use { it.readBytes() }.toString(Charsets.UTF_8)
        val said = try { JSONObject(text) } catch (e: JSONException) { throw CloudException("My Apps answered ${a.status}", null, e) }
        if (a.status >= 400) throw CloudException(said.optString("error", "My Apps answered ${a.status}"), said.optString("code").ifEmpty { null })
        return said
    }

    private fun onMain(what: () -> Unit) {
        val done = CountDownLatch(1); var failed: Throwable? = null
        main.post { try { what() } catch (e: Exception) { failed = e } finally { done.countDown() } }
        done.await(); failed?.let { throw it }
    }
    private fun say(s: CloudStatus) { synchronized(gate) { if (now == s) return; now = s }; main.post { listener.status(s) } }

    private fun write() {
        fun keep(k: String, v: String?) {
            if (v == null) db.delete("state", "k = ?", arrayOf(k))
            else db.insertWithOnConflict("state", null, ContentValues().apply { put("k", k); put("v", v) }, SQLiteDatabase.CONFLICT_REPLACE)
        }
        keep("signedIn", if (signedIn) "1" else "0"); keep("name", name); keep("email", email); keep("epoch", epoch)
        keep("fresh", if (fresh) "1" else "0"); keep("last", "$last"); keep("newest", "$newest")
    }

    /** For tests: an app keeps its Cloud as long as it runs. */
    fun close() { synchronized(gate) { closed = true }; hangUp(); wake.release() }

    private class Store(context: Context, name: String?) : SQLiteOpenHelper(context, name, null, 1) {
        override fun onCreate(db: SQLiteDatabase) {
            db.execSQL("CREATE TABLE state (k TEXT PRIMARY KEY, v TEXT NOT NULL)")
            db.execSQL("CREATE TABLE outbox (n INTEGER PRIMARY KEY AUTOINCREMENT, id TEXT NOT NULL UNIQUE, at INTEGER NOT NULL, text TEXT)")
        }
        override fun onUpgrade(db: SQLiteDatabase, oldVersion: Int, newVersion: Int) {}
    }

    /** How questions reach the server. [status] 0 means that it can't be reached. */
    interface Door { fun ask(what: String, body: String?): Answer }
    class Answer(val status: Int, val date: Long, val body: InputStream)

    companion object {
        const val MY_APPS = "com.arafeh.myapps"
        const val PAGE = "https://ocivm0.tail663633.ts.net:10000"
        const val MAX_ITEM = 512 * 1024
        internal const val AUTHORITY = "com.arafeh.myapps.cloud"
        private const val SIGN_IN = "com.arafeh.myapps.SIGN_IN"
        private const val BATCH = 200
        private const val BATCH_BYTES = 2 * 1024 * 1024
        private val goodId = Regex("[A-Za-z0-9_.:-]{1,100}")
    }
}

/** My Apps on this phone. It checks who asks, adds the key and passes the question on; bodies go through pipes. */
private class MyAppsDoor(private val app: Context) : Cloud.Door {
    override fun ask(what: String, body: String?): Cloud.Answer {
        // Another app could have taken the name while My Apps isn't here.
        if (app.packageManager.checkSignatures(app.packageName, Cloud.MY_APPS) != PackageManager.SIGNATURE_MATCH) throw CloudException("My Apps is not on this phone.", "no-store")
        // Unstable: when My Apps is updated or stopped, Android would otherwise stop this app with it.
        val client: ContentProviderClient = app.contentResolver.acquireUnstableContentProviderClient(Cloud.AUTHORITY) ?: throw CloudException("Update My Apps, then try again.", "old-store")
        var give: ParcelFileDescriptor? = null
        try {
            val extras = Bundle()
            if (body != null) {
                val (read, write) = ParcelFileDescriptor.createPipe()
                give = read; extras.putParcelable("body", read)
                thread(name = "My Apps question", isDaemon = true) { try { ParcelFileDescriptor.AutoCloseOutputStream(write).use { it.write(body.toByteArray()) } } catch (_: IOException) { /* My Apps stopped reading, and its answer says why */ } }
            }
            val said = client.call("ask", what, extras) ?: throw CloudException("My Apps did not answer.", "offline")
            @Suppress("DEPRECATION") val pipe = said.getParcelable<ParcelFileDescriptor>("body")
            return Cloud.Answer(said.getInt("status"), said.getLong("date"), if (pipe == null) ByteArrayInputStream(ByteArray(0)) else Whole(pipe))
        } catch (e: RemoteException) { throw CloudException("My Apps was stopped.", "offline", e)
        } catch (e: SecurityException) { throw CloudException("My Apps doesn't know this app.", "not-allowed", e)
        } finally { give?.close(); @Suppress("DEPRECATION") client.release() }
    }

    /** Fails at the end when My Apps couldn't pass on all of the answer, so half of one is never taken for a whole one. */
    private class Whole(private val pipe: ParcelFileDescriptor) : InputStream() {
        private val from = FileInputStream(pipe.fileDescriptor)
        override fun read(): Int { val one = ByteArray(1); return if (read(one, 0, 1) < 0) -1 else one[0].toInt() and 0xff }
        override fun read(b: ByteArray, off: Int, len: Int): Int { val n = from.read(b, off, len); if (n < 0) pipe.checkError(); return n }
        override fun close() = pipe.close()
    }
}
