// Browser-only asynchronous request bridge. The actual engine owns suspended
// ResourceLoader continuations; no listener JavaScript runs in sync native IPC.
struct ExtensionRequestClientV1 {
    int version;const void* clientInfo;
    void(*willSendRequest)(Ref,Ref,uint64_t,uint64_t,Ref,Ref,Ref,const void*);
    void(*didCancelRequest)(uint64_t,uint32_t,const void*);
};
static_assert(sizeof(ExtensionRequestClientV1)==32,"Pinned x64 request client ABI");
static bool(*requestSetClient)(Ref,const ExtensionRequestClientV1*);
static bool(*requestComplete)(uint64_t,bool,Ref,Ref);
static Ref(*requestCreateURL)(const char*);
static bool(*requestSetAlias)(uint64_t,Ref);
struct ExtensionPendingRequest {Ref page;int tabId;};
static std::unordered_map<uint64_t,ExtensionPendingRequest> extensionPendingRequests;
static bool requestInterestsEnabled=false;
static void postRequestCancelled(uint64_t task,const ExtensionPendingRequest& request){
    postJson("FluentExtensions.RequestInterceptCancelled","{\"taskId\":"+quote(std::to_string(task))+",\"processId\":"+quote(processToken())+",\"tabId\":"+std::to_string(request.tabId)+"}");
}
static void requestTaskCancelled(uint64_t task,uint32_t,const void*){
    auto found=extensionPendingRequests.find(task);if(found==extensionPendingRequests.end())return;
    auto request=found->second;extensionPendingRequests.erase(found);postRequestCancelled(task,request);
}
static void requestTaskStarted(Ref page,Ref frame,uint64_t task,uint64_t nativeRequest,Ref,Ref,Ref metadata,const void*){
    try{
        if(!requestInterestsEnabled || registrations.count(page)){requestComplete(task,false,nullptr,nullptr);return;}
        if(!page || !frame || WKBundleFrameGetPage(frame)!=page || (!userTabs.count(page) && !bootstrapCreationPage(page)) || extensionPendingRequests.size()>=256){requestComplete(task,true,nullptr,nullptr);return;}
        identifyFrame(page,frame);auto parent=WKBundleFrameGetParentFrame(frame);int parentId=-1;
        if(parent && WKBundleFrameGetPage(parent)==page){identifyFrame(page,parent);parentId=frameNumber(page,parent);}
        auto text=wkText(metadata);if(text.size()>1024*1024)throw std::runtime_error("Request metadata exceeds quota");
        CreationParser parsed(text);auto url=optionalText(parsed.context,parsed.root,"url");
        if(url.rfind("http://",0)!=0 && url.rfind("https://",0)!=0){requestComplete(task,false,nullptr,nullptr);return;}
        const auto tab=userTabs.at(page);extensionPendingRequests.emplace(task,ExtensionPendingRequest{page,tab.tabId});
        if(requestSetAlias){auto alias=WKStringCreateWithUTF8CString((processToken()+":"+std::to_string(nativeRequest)).c_str());requestSetAlias(nativeRequest,alias);WKRelease(alias);}
        // The initial-main exception is joined to the UI's actual native frame;
        // a browser frame number or a blank display URL cannot grant it alone.
        auto nativeFrame=optionalText(parsed.context,parsed.root,"nativeFrameId");
        if(nativeFrame.empty() || nativeFrame.size()>20 || nativeFrame.find_first_not_of("0123456789")!=std::string::npos)throw std::runtime_error("Missing native request frame identity");
        postJson("FluentExtensions.RequestIntercept","{\"taskId\":"+quote(std::to_string(task))+",\"processId\":"+quote(processToken())+",\"tabId\":"+std::to_string(tab.tabId)+",\"windowId\":"+std::to_string(tab.windowId)+",\"nativeFrameId\":"+quote(nativeFrame)+",\"browserFrameId\":"+std::to_string(frameNumber(page,frame))+",\"parentFrameId\":"+std::to_string(parentId)+",\"metadata\":"+text+"}");
    }catch(...){extensionPendingRequests.erase(task);if(requestComplete)requestComplete(task,true,nullptr,nullptr);}
}
static void setRequestInterests(bool enabled){
    if(!requestSetClient || !requestComplete || !requestCreateURL)return;
    if(requestInterestsEnabled==enabled)return;
    requestInterestsEnabled=enabled;
    if(enabled){const ExtensionRequestClientV1 client{1,nullptr,requestTaskStarted,requestTaskCancelled};if(!requestSetClient(bundle,&client))requestInterestsEnabled=false;}
    else requestSetClient(bundle,nullptr);
}
static void initializeRequestAPI(){
    auto module=GetModuleHandleW(L"WebKit2.dll");
    requestSetClient=reinterpret_cast<decltype(requestSetClient)>(GetProcAddress(module,"WKBundleSetExtensionRequestClientV1"));
    requestComplete=reinterpret_cast<decltype(requestComplete)>(GetProcAddress(module,"WKBundleCompleteExtensionRequestV1"));
    requestCreateURL=reinterpret_cast<decltype(requestCreateURL)>(GetProcAddress(module,"WKURLCreateWithUTF8CString"));
    requestSetAlias=reinterpret_cast<decltype(requestSetAlias)>(GetProcAddress(module,"WKBundleSetExtensionRequestAliasV2"));
}
static void resetRequestInterests(){setRequestInterests(false);}
static void requestPageDestroyed(Ref page){
    std::vector<uint64_t> removed;for(const auto& pair:extensionPendingRequests)if(pair.second.page==page)removed.push_back(pair.first);
    for(auto task:removed){auto found=extensionPendingRequests.find(task);if(found==extensionPendingRequests.end())continue;auto request=found->second;extensionPendingRequests.erase(found);postRequestCancelled(task,request);if(requestComplete)requestComplete(task,true,nullptr,nullptr);}
}
static bool requestContextMessage(const std::string& message,Ref data){
    if(message!="FluentExtensions.RequestInterests")return false;
    CreationParser parser(wkText(data));requireCurrentCreationOwner(parser.context,parser.root);auto value=property(parser.context,parser.root,"enabled");
    if(JSValueGetType(parser.context,value)!=2)throw std::runtime_error("Invalid request listener state");setRequestInterests(JSValueToBoolean(parser.context,value));return true;
}
static bool requestPageMessage(Ref page,const std::string& message,Ref data){
    if(message!="FluentExtensions.CompleteRequest")return false;
    CreationParser parser(wkText(data));if(optionalText(parser.context,parser.root,"processId")!=processToken())return true;
    const auto taskText=optionalText(parser.context,parser.root,"taskId");size_t used=0;auto task=std::stoull(taskText,&used);if(!task || used!=taskText.size() || std::to_string(task)!=taskText)throw std::runtime_error("Invalid native request identity");
    auto found=extensionPendingRequests.find(task);if(found==extensionPendingRequests.end() || found->second.page!=page)return true;
    auto cancellation=property(parser.context,parser.root,"cancel");if(JSValueGetType(parser.context,cancellation)!=2)throw std::runtime_error("Invalid native request decision");
    auto redirect=optionalText(parser.context,parser.root,"redirectUrl");if(redirect.size()>8192)throw std::runtime_error("Request redirect exceeds limit");
    const bool cancel=JSValueToBoolean(parser.context,cancellation);Ref target=nullptr;
    if(!cancel && !redirect.empty()){
        if(redirect.rfind("https://",0)!=0 && redirect.rfind("http://",0)!=0 && redirect.rfind("fluent-extension-resource://",0)!=0 && redirect.rfind("moz-extension://",0)!=0)throw std::runtime_error("Invalid native request redirect scheme");
        target=requestCreateURL(redirect.c_str());if(!target)throw std::runtime_error("Invalid request redirect URL");
    }
    extensionPendingRequests.erase(found);
    if(requestComplete && !requestComplete(task,cancel,target,nullptr))requestComplete(task,false,nullptr,nullptr);
    if(target)WKRelease(target);return true;
}
