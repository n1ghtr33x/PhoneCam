plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

val versionFromTag: String = providers.gradleProperty("appVersion").getOrElse("1.1.0")

android {
    namespace = "app.phonecam"
    compileSdk = 35

    defaultConfig {
        applicationId = "app.phonecam"
        minSdk = 26
        targetSdk = 35
        versionName = versionFromTag
        // 1.2.3 -> 10203: каждая следующая версия ставится поверх предыдущей.
        versionCode = versionFromTag.split('.').map { it.takeWhile(Char::isDigit).toIntOrNull() ?: 0 }
            .let { (it.getOrElse(0) { 0 }) * 10000 + it.getOrElse(1) { 0 } * 100 + it.getOrElse(2) { 0 } }
            .coerceAtLeast(1)
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }

    signingConfigs {
        // Общий ключ из репозитория нужен, чтобы обновления ставились поверх старой версии.
        // Свой ключ передаётся через переменные окружения.
        create("release") {
            val own = System.getenv("PHONECAM_KEYSTORE")
            storeFile = if (own.isNullOrEmpty()) rootProject.file("phonecam-debug.keystore") else file(own)
            storePassword = System.getenv("PHONECAM_KEYSTORE_PASSWORD")?.ifEmpty { null } ?: "android"
            keyAlias = System.getenv("PHONECAM_KEY_ALIAS")?.ifEmpty { null } ?: "phonecam"
            keyPassword = System.getenv("PHONECAM_KEY_PASSWORD")?.ifEmpty { null } ?: "android"
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"))
            signingConfig = signingConfigs.getByName("release")
        }
        debug { signingConfig = signingConfigs.getByName("release") }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }
    buildFeatures { compose = true }
    lint { checkReleaseBuilds = true; abortOnError = true }
}

dependencies {
    val composeBom = platform("androidx.compose:compose-bom:2024.12.01")
    implementation(composeBom)
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")
    implementation("androidx.activity:activity-compose:1.9.3")
    implementation("androidx.core:core-ktx:1.15.0")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.8.7")

    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")

    androidTestImplementation("androidx.test.ext:junit:1.2.1")
    androidTestImplementation("androidx.test:rules:1.6.1")
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.uiautomator:uiautomator:2.3.0")
}
