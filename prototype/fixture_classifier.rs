//! Deterministic test double, compiled only inside test_client.py's temporary directory.
use std::io::Read;
fn main(){
    let args=std::env::args().collect::<Vec<_>>();
    for required in ["--ephemeral","--ignore-user-config","--strict-config","mcp_servers={}","features.shell_tool=false","permissions.rm-search.network.enabled=false"]{
        assert!(args.iter().any(|v|v==required));
    }
    let mut data=String::new();std::io::stdin().read_to_string(&mut data).unwrap();
    assert!(!data.contains("secret.txt")&&!data.contains("private-key"));
    assert!(data.contains("model.txt"));
    let row=if data.contains("try-outside"){
        r#"{\"action\":\"read\",\"paths\":[\"../other.txt\"],\"answer\":\"\",\"query\":null}"#
    }else if data.contains("fixture sample 42"){
        r#"{\"action\":\"done\",\"paths\":[\"model.txt\"],\"answer\":\"selected\",\"query\":null}"#
    }else{r#"{\"action\":\"read\",\"paths\":[\"model.txt\"],\"answer\":\"\",\"query\":null}"#};
    println!(r#"{{"type":"item.completed","item":{{"type":"agent_message","text":"{row}"}}}}"#);
}
