// Pushee Unity SDK, iOS plugin: APNs token, notification permission, the UNUserNotificationCenter
// delegate (foreground presentation, taps), device facts and the Keychain. All HTTP, the queue and
// the retry rules live in the C# core; this file never talks to the network.
//
// Never log the token, the device secret or a payload here (contract, Storage rule 6).

#import <Foundation/Foundation.h>
#import <Security/Security.h>
#import <UIKit/UIKit.h>
#import <UserNotifications/UserNotifications.h>
#include <stdlib.h>
#include <string.h>
#include <sys/utsname.h>

#import "AppDelegateListener.h"
#import "PusheeUnityBridge.h"

extern "C" void UnitySendMessage(const char *obj, const char *method, const char *msg);

static NSString *const PusheeReceiver = @"PusheeBridgeReceiver";
static NSString *const PusheeKeychainService = @"pushee";
static const NSUInteger PusheeMaxPending = 20;

static char *PusheeCopy(NSString *value)
{
    if (value == nil) {
        return NULL;
    }
    const char *utf8 = [value UTF8String];
    if (utf8 == NULL) {
        return NULL;
    }
    size_t length = strlen(utf8) + 1;
    char *copy = (char *)malloc(length);
    if (copy != NULL) {
        memcpy(copy, utf8, length);
    }
    return copy;
}

static NSString *PusheeJSON(id object)
{
    if (object == nil || ![NSJSONSerialization isValidJSONObject:object]) {
        return nil;
    }
    NSData *data = [NSJSONSerialization dataWithJSONObject:object options:0 error:nil];
    return data == nil ? nil : [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
}

static void PusheeSend(NSString *method, NSString *message)
{
    if (message == nil) {
        return;
    }
    dispatch_async(dispatch_get_main_queue(), ^{
        UnitySendMessage([PusheeReceiver UTF8String], [method UTF8String], [message UTF8String]);
    });
}

static void PusheeSendResult(int requestId, NSString *value, NSString *error)
{
    NSMutableDictionary *result = [NSMutableDictionary dictionaryWithObject:@(requestId) forKey:@"id"];
    if (value != nil) {
        result[@"value"] = value;
    }
    if (error != nil) {
        result[@"error"] = error;
    }
    PusheeSend(@"OnBridgeResult", PusheeJSON(result));
}

static NSString *PusheePermissionString(UNAuthorizationStatus status)
{
    switch (status) {
        case UNAuthorizationStatusAuthorized:
            return @"granted";
        case UNAuthorizationStatusProvisional:
            return @"provisional";
        case UNAuthorizationStatusDenied:
            return @"denied";
        case UNAuthorizationStatusNotDetermined:
            return @"notDetermined";
        default:
            break;
    }
    if (@available(iOS 14.0, *)) {
        if (status == UNAuthorizationStatusEphemeral) {
            return @"ephemeral";
        }
    }
    return @"denied";
}

static NSString *PusheeHex(NSData *data)
{
    const unsigned char *bytes = (const unsigned char *)[data bytes];
    NSMutableString *hex = [NSMutableString stringWithCapacity:data.length * 2];
    for (NSUInteger i = 0; i < data.length; i++) {
        [hex appendFormat:@"%02x", bytes[i]];
    }
    return hex;
}

/// One notification event as the C# BridgeParser reads it. The userInfo is dropped when it is not
/// valid JSON (it always is for an APNs payload).
static NSDictionary *PusheeEvent(UNNotification *notification, NSString *kind, NSString *actionId)
{
    UNNotificationContent *content = notification.request.content;
    NSMutableDictionary *event = [NSMutableDictionary dictionary];
    if (kind != nil) {
        event[@"kind"] = kind;
    }
    NSDictionary *userInfo = content.userInfo;
    event[@"payload"] = (userInfo != nil && [NSJSONSerialization isValidJSONObject:userInfo]) ? userInfo : @{};
    if (content.title.length > 0) {
        event[@"title"] = content.title;
    }
    if (content.body.length > 0) {
        event[@"body"] = content.body;
    }
    if (actionId != nil) {
        event[@"actionId"] = actionId;
    }
    return event;
}

/// A silent (background) push: `aps` holds `content-available: 1` (and maybe `badge`), no alert, no
/// sound. The C# PayloadParser.IsSilentIos applies the same rule.
static BOOL PusheeIsSilent(NSDictionary *userInfo)
{
    id aps = userInfo[@"aps"];
    if (![aps isKindOfClass:[NSDictionary class]]) {
        return NO;
    }
    NSDictionary *dict = (NSDictionary *)aps;
    if (dict[@"alert"] != nil || dict[@"sound"] != nil) {
        return NO;
    }
    id flag = dict[@"content-available"];
    return [flag respondsToSelector:@selector(intValue)] && [flag intValue] == 1;
}

@interface PusheeUnityPlugin : NSObject <AppDelegateListener, UNUserNotificationCenterDelegate>
@property (nonatomic, strong) id<UNUserNotificationCenterDelegate> previousDelegate;
@property (nonatomic, copy) NSString *token;
@property (nonatomic, strong) NSMutableArray<NSDictionary *> *pending;
@property (nonatomic, assign) BOOL listening;
+ (instancetype)shared;
@end

@implementation PusheeUnityPlugin

+ (instancetype)shared
{
    static PusheeUnityPlugin *instance;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        instance = [[PusheeUnityPlugin alloc] init];
        instance.pending = [NSMutableArray array];
    });
    return instance;
}

+ (void)load
{
    // As early as possible: a tap that launches the app is delivered to the delegate that is set
    // when launching finishes. didFinishLaunching below takes over again if another plugin replaced it.
    PusheeUnityPlugin *plugin = [PusheeUnityPlugin shared];
    UnityRegisterAppDelegateListener(plugin);
    [plugin installDelegate];
}

- (void)installDelegate
{
    UNUserNotificationCenter *center = [UNUserNotificationCenter currentNotificationCenter];
    id<UNUserNotificationCenterDelegate> current = center.delegate;
    if (current == self) {
        return;
    }
    if (current != nil) {
        // Chained: every callback is forwarded to it, so another plugin keeps working.
        self.previousDelegate = current;
    }
    center.delegate = self;
}

// MARK: - AppDelegateListener / LifeCycleListener

- (void)didFinishLaunching:(NSNotification *)notification
{
    [self installDelegate];
}

- (void)didRegisterForRemoteNotificationsWithDeviceToken:(NSNotification *)notification
{
    // Unity passes the token NSData as the notification's userInfo (AppController_SendNotificationWithArg).
    // Newer player builds use a dictionary; take the first NSData value then.
    id info = notification.userInfo;
    NSData *data = nil;
    if ([info isKindOfClass:[NSData class]]) {
        data = (NSData *)info;
    } else if ([info isKindOfClass:[NSDictionary class]]) {
        for (id value in [(NSDictionary *)info allValues]) {
            if ([value isKindOfClass:[NSData class]]) {
                data = (NSData *)value;
                break;
            }
        }
    }
    if (data == nil || data.length == 0) {
        return;
    }
    NSString *hex = PusheeHex(data);
    BOOL send = NO;
    @synchronized (self) {
        if (![hex isEqualToString:self.token]) {
            self.token = hex;
            send = self.listening;
        }
    }
    if (send) {
        PusheeSend(@"OnPushToken", hex);
    }
}

- (void)didReceiveRemoteNotification:(NSNotification *)notification
{
    // UnityAppController's application:didReceiveRemoteNotification:fetchCompletionHandler: posts the
    // push's userInfo here and calls the completion handler itself. Only a silent (background) push
    // is reported: a visible one reaches willPresentNotification / the tap instead (no double report).
    NSDictionary *userInfo = [notification.userInfo isKindOfClass:[NSDictionary class]] ? (NSDictionary *)notification.userInfo : nil;
    if (userInfo == nil || !PusheeIsSilent(userInfo)) {
        return;
    }
    NSMutableDictionary *event = [NSMutableDictionary dictionaryWithObject:@"received" forKey:@"kind"];
    event[@"payload"] = [NSJSONSerialization isValidJSONObject:userInfo] ? userInfo : @{};
    [self report:event method:@"OnNotificationReceived"];
}

- (void)didFailToRegisterForRemoteNotificationsWithError:(NSNotification *)notification
{
    NSLog(@"[Pushee] iOS did not issue an APNs token. Check the Push Notifications capability and the aps-environment entitlement.");
}

// MARK: - Events

- (void)report:(NSDictionary *)event method:(NSString *)method
{
    BOOL live;
    @synchronized (self) {
        live = self.listening;
        if (!live) {
            [self.pending addObject:event];
            while (self.pending.count > PusheeMaxPending) {
                [self.pending removeObjectAtIndex:0];
            }
        }
    }
    if (live) {
        NSMutableDictionary *message = [event mutableCopy];
        [message removeObjectForKey:@"kind"];
        PusheeSend(method, PusheeJSON(message));
    }
}

- (NSString *)takePending
{
    NSArray *events;
    @synchronized (self) {
        events = [self.pending copy];
        [self.pending removeAllObjects];
        self.listening = YES;
    }
    return PusheeJSON(events) ?: @"[]";
}

// MARK: - UNUserNotificationCenterDelegate

- (void)userNotificationCenter:(UNUserNotificationCenter *)center
       willPresentNotification:(UNNotification *)notification
         withCompletionHandler:(void (^)(UNNotificationPresentationOptions))completionHandler
{
    // In the foreground the app is running, so this is where `received` can be reported for a
    // plain push (contract, "Reporting received on iOS").
    [self report:PusheeEvent(notification, @"received", nil) method:@"OnNotificationReceived"];

    id<UNUserNotificationCenterDelegate> previous = self.previousDelegate;
    if ([previous respondsToSelector:@selector(userNotificationCenter:willPresentNotification:withCompletionHandler:)]) {
        [previous userNotificationCenter:center willPresentNotification:notification withCompletionHandler:completionHandler];
        return;
    }
    if (@available(iOS 14.0, *)) {
        completionHandler(UNNotificationPresentationOptionBanner | UNNotificationPresentationOptionList | UNNotificationPresentationOptionSound);
    } else {
        completionHandler(UNNotificationPresentationOptionAlert | UNNotificationPresentationOptionSound);
    }
}

- (void)userNotificationCenter:(UNUserNotificationCenter *)center
    didReceiveNotificationResponse:(UNNotificationResponse *)response
             withCompletionHandler:(void (^)(void))completionHandler
{
    NSString *action = response.actionIdentifier;
    if (![action isEqualToString:UNNotificationDismissActionIdentifier]) {
        NSString *actionId = [action isEqualToString:UNNotificationDefaultActionIdentifier] ? nil : action;
        [self report:PusheeEvent(response.notification, @"opened", actionId) method:@"OnNotificationOpened"];
    }

    id<UNUserNotificationCenterDelegate> previous = self.previousDelegate;
    if ([previous respondsToSelector:@selector(userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:)]) {
        [previous userNotificationCenter:center didReceiveNotificationResponse:response withCompletionHandler:completionHandler];
        return;
    }
    completionHandler();
}

- (void)userNotificationCenter:(UNUserNotificationCenter *)center openSettingsForNotification:(UNNotification *)notification
{
    id<UNUserNotificationCenterDelegate> previous = self.previousDelegate;
    if ([previous respondsToSelector:@selector(userNotificationCenter:openSettingsForNotification:)]) {
        [previous userNotificationCenter:center openSettingsForNotification:notification];
    }
}

@end

// MARK: - Device facts

/// aps-environment of the embedded provisioning profile: development -> sandbox. App Store builds
/// have no profile and use production (contract rule 9).
static NSString *PusheeApnsEnvironment(void)
{
    NSString *path = [[NSBundle mainBundle] pathForResource:@"embedded" ofType:@"mobileprovision"];
    if (path == nil) {
        return @"production";
    }
    NSData *data = [NSData dataWithContentsOfFile:path];
    NSString *text = data == nil ? nil : [[NSString alloc] initWithData:data encoding:NSISOLatin1StringEncoding];
    NSRange start = [text rangeOfString:@"<?xml"];
    NSRange end = [text rangeOfString:@"</plist>"];
    if (start.location == NSNotFound || end.location == NSNotFound || end.location < start.location) {
        return @"production";
    }
    NSString *plistText = [text substringWithRange:NSMakeRange(start.location, NSMaxRange(end) - start.location)];
    NSData *plistData = [plistText dataUsingEncoding:NSISOLatin1StringEncoding];
    NSDictionary *plist = [NSPropertyListSerialization propertyListWithData:plistData options:NSPropertyListImmutable format:nil error:nil];
    NSDictionary *entitlements = [plist isKindOfClass:[NSDictionary class]] ? plist[@"Entitlements"] : nil;
    NSString *env = [entitlements isKindOfClass:[NSDictionary class]] ? entitlements[@"aps-environment"] : nil;
    return [env isEqualToString:@"development"] ? @"sandbox" : @"production";
}

static NSString *PusheeDeviceModel(void)
{
    NSString *simulated = [[NSProcessInfo processInfo] environment][@"SIMULATOR_MODEL_IDENTIFIER"];
    if (simulated.length > 0) {
        return simulated;
    }
    struct utsname info;
    if (uname(&info) != 0) {
        return nil;
    }
    return [NSString stringWithUTF8String:info.machine];
}

// MARK: - Keychain

static NSMutableDictionary *PusheeKeychainQuery(NSString *key)
{
    return [@{
        (__bridge id)kSecClass: (__bridge id)kSecClassGenericPassword,
        (__bridge id)kSecAttrService: PusheeKeychainService,
        (__bridge id)kSecAttrAccount: key,
    } mutableCopy];
}

// MARK: - C API

extern "C" {

char *PusheeIos_GetDeviceInfo(void)
{
    NSBundle *bundle = [NSBundle mainBundle];
    NSMutableDictionary *info = [NSMutableDictionary dictionary];
    info[@"appIdentifier"] = bundle.bundleIdentifier ?: @"";
    NSString *timezone = [NSTimeZone localTimeZone].name;
    if (timezone.length > 0) {
        info[@"timezone"] = timezone;
    }
    NSString *language = [NSLocale preferredLanguages].firstObject;
    if (language.length > 0) {
        info[@"language"] = language;
    }
    NSString *country = [[NSLocale currentLocale] objectForKey:NSLocaleCountryCode];
    if (country.length > 0) {
        info[@"country"] = country;
    }
    info[@"apnsEnvironment"] = PusheeApnsEnvironment();
    NSString *appVersion = [bundle objectForInfoDictionaryKey:@"CFBundleShortVersionString"];
    if ([appVersion isKindOfClass:[NSString class]] && appVersion.length > 0) {
        info[@"appVersion"] = appVersion;
    }
    info[@"osVersion"] = [UIDevice currentDevice].systemVersion ?: @"";
    NSString *model = PusheeDeviceModel();
    if (model.length > 0) {
        info[@"deviceModel"] = model;
    }
    return PusheeCopy(PusheeJSON(info));
}

void PusheeIos_GetPermissionStatus(int requestId)
{
    [[UNUserNotificationCenter currentNotificationCenter] getNotificationSettingsWithCompletionHandler:^(UNNotificationSettings *settings) {
        PusheeSendResult(requestId, PusheePermissionString(settings.authorizationStatus), nil);
    }];
}

void PusheeIos_RequestPermission(int requestId)
{
    UNUserNotificationCenter *center = [UNUserNotificationCenter currentNotificationCenter];
    UNAuthorizationOptions options = UNAuthorizationOptionAlert | UNAuthorizationOptionSound | UNAuthorizationOptionBadge;
    [center requestAuthorizationWithOptions:options completionHandler:^(BOOL granted, NSError *error) {
        dispatch_async(dispatch_get_main_queue(), ^{
            [[UIApplication sharedApplication] registerForRemoteNotifications];
        });
        [center getNotificationSettingsWithCompletionHandler:^(UNNotificationSettings *settings) {
            PusheeSendResult(requestId, PusheePermissionString(settings.authorizationStatus), nil);
        }];
    }];
}

char *PusheeIos_GetPushToken(void)
{
    // APNs issues a token without notification permission; the device registers with
    // notifications_enabled false until permission is granted (contract rule 13).
    dispatch_async(dispatch_get_main_queue(), ^{
        [[UIApplication sharedApplication] registerForRemoteNotifications];
    });
    PusheeUnityPlugin *plugin = [PusheeUnityPlugin shared];
    NSString *token;
    @synchronized (plugin) {
        token = plugin.token;
    }
    return PusheeCopy(token);
}

char *PusheeIos_TakePendingEvents(void)
{
    return PusheeCopy([[PusheeUnityPlugin shared] takePending]);
}

char *PusheeIos_SecureGet(const char *key, int *status)
{
    if (key == NULL) {
        if (status != NULL) *status = 2;
        return NULL;
    }
    NSMutableDictionary *query = PusheeKeychainQuery([NSString stringWithUTF8String:key]);
    query[(__bridge id)kSecReturnData] = @YES;
    query[(__bridge id)kSecMatchLimit] = (__bridge id)kSecMatchLimitOne;
    CFTypeRef result = NULL;
    OSStatus code = SecItemCopyMatching((__bridge CFDictionaryRef)query, &result);
    if (code == errSecItemNotFound) {
        if (status != NULL) *status = 1;
        return NULL;
    }
    if (code != errSecSuccess || result == NULL) {
        // For example errSecInteractionNotAllowed before the first unlock: an error, never "no item",
        // so the core does not generate a new secret for a known token (contract rule 3).
        if (result != NULL) CFRelease(result);
        if (status != NULL) *status = 2;
        return NULL;
    }
    NSData *data = (__bridge_transfer NSData *)result;
    NSString *value = [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
    if (value == nil) {
        if (status != NULL) *status = 2;
        return NULL;
    }
    if (status != NULL) *status = 0;
    return PusheeCopy(value);
}

int PusheeIos_SecureSet(const char *key, const char *value)
{
    if (key == NULL || value == NULL) {
        return 0;
    }
    NSMutableDictionary *query = PusheeKeychainQuery([NSString stringWithUTF8String:key]);
    NSData *data = [[NSString stringWithUTF8String:value] dataUsingEncoding:NSUTF8StringEncoding];
    NSDictionary *update = @{
        (__bridge id)kSecValueData: data,
        (__bridge id)kSecAttrAccessible: (__bridge id)kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly,
    };
    OSStatus code = SecItemUpdate((__bridge CFDictionaryRef)query, (__bridge CFDictionaryRef)update);
    if (code == errSecItemNotFound) {
        [query addEntriesFromDictionary:update];
        code = SecItemAdd((__bridge CFDictionaryRef)query, NULL);
    }
    return code == errSecSuccess ? 1 : 0;
}

int PusheeIos_SecureDelete(const char *key)
{
    if (key == NULL) {
        return 0;
    }
    OSStatus code = SecItemDelete((__bridge CFDictionaryRef)PusheeKeychainQuery([NSString stringWithUTF8String:key]));
    return (code == errSecSuccess || code == errSecItemNotFound) ? 1 : 0;
}

}  // extern "C"
