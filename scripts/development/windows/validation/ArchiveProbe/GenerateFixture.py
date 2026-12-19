import argparse
from email.message import EmailMessage
from pathlib import Path
from uuid import uuid4

parser = argparse.ArgumentParser(description='Generate synthetic mail fixtures for ArchiveProbe.')
parser.add_argument('--output', required=True, help='Directory that will receive the generated fixture.')
args = parser.parse_args()

target = Path(args.output).resolve()
target.mkdir(parents=True, exist_ok=True)
account_folder = target / str(uuid4())
account_folder.mkdir()
for subject in ['测试发票', '其他文件']:
    message = EmailMessage()
    message['Subject'] = subject
    message.set_content('synthetic sample')
    for filename in ['../../测试.pdf', 'con.csv', 'example.exe', '重复.pdf']:
        content = b'%PDF-1.4\n%%EOF' if filename.endswith('pdf') else filename.encode()
        message.add_attachment(content, maintype='application', subtype='octet-stream', filename=filename)
    message_folder = account_folder / str(uuid4())
    message_folder.mkdir()
    (message_folder / 'mail.eml').write_bytes(message.as_bytes())

print(target)
